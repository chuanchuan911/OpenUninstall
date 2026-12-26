/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): fall back to current-user PackageManager query when non-elevated; use Package.DisplayName directly and parallelize package metadata extraction; add bounded uninstall wait timeout and protect framework/resource/core system Store packages.
    Modified by OpenUninstall (2026): revalidate current-user identity and protection at removal and bound asynchronous completion.
    Modified by OpenUninstall (2026): preserve protected identities on metadata failure and verify removal against the OS.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Management.Deployment;
using System.Xml;

namespace StoreAppHelper
{
    public static class AppManager
    {
        public static void UninstallApp(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName) || IsCriticalInboxStorePackage(fullName.Split('_')[0]))
                throw new UnauthorizedAccessException("A protected or unidentified Store package cannot be removed.");

            var packageManager = new PackageManager();
            var package = CurrentUserPackages(packageManager)
                .SingleOrDefault(p => string.Equals(p.Id.FullName, fullName, StringComparison.OrdinalIgnoreCase));
            if (package == null || package.Status.Disabled || package.Status.NotAvailable || IsProtectedPackage(package))
                throw new UnauthorizedAccessException("This Store package is protected or not available for the current user.");

            // Use the OS identity from this lookup, never the string provided by the caller.
            var identity = package.Id.FullName;
            var removal = packageManager.RemovePackageAsync(identity);
            try
            {
                var result = removal.AsTask().WaitAsync(TimeSpan.FromMinutes(10)).GetAwaiter().GetResult();
                if (result.ExtendedErrorCode != null)
                    throw new IOException(result.ErrorText, result.ExtendedErrorCode);
                VerifyRemoved(identity, CurrentUserPackages(packageManager).Select(p => p.Id.FullName));
            }
            catch (TimeoutException)
            {
                try { removal.Cancel(); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
                throw;
            }
        }

        private static void VerifyRemoved(string identity, IEnumerable<string> current)
        {
            if (current.Any(name => string.IsNullOrWhiteSpace(name) ||
                    name.Equals(identity, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Could not confirm removal of the Store package for the current user.");
        }

        private static IEnumerable<Package> CurrentUserPackages(PackageManager manager)
            => manager.FindPackagesForUserWithPackageTypes(string.Empty, PackageTypes.Main);

        private static bool IsProtectedPackage(Package package)
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var path = package.InstalledLocation?.Path;
            return package.SignatureKind == PackageSignatureKind.System ||
                   package.IsFramework || package.IsResourcePackage || package.IsBundle ||
                   string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(windows) ||
                   path.Equals(windows, StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   IsCriticalInboxStorePackage(package.Id.Name);
        }

        public static IEnumerable<App> QueryApps()
        {
            var packages = CurrentUserPackages(new PackageManager());
            var activePackages = packages
                .Where(p => !p.Status.Disabled && !p.Status.NotAvailable)
                .ToList();

            return activePackages
                .AsParallel()
                .WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount, 4, 8))
                .Select(p => TryCreateAppFromPackage(p) ??
                    new App(p.Id.FullName, p.Id.Name, "", null, p.InstalledLocation?.Path, isProtected: true))
                .ToList();
        }

        private static App TryCreateAppFromPackage(Package package)
        {
            var manifestContents = TryGetAppManifest(package);
            if (manifestContents == null) return null;
            try
            {
                var installPath = package.InstalledLocation.Path;
                var externalPath = package.EffectiveLocation.Path.Equals(installPath, StringComparison.OrdinalIgnoreCase) ? null : package.EffectiveLocation.Path;

                var xmlDoc = new XmlDocument { XmlResolver = null };
                xmlDoc.LoadXml(manifestContents);
                // namespaces are mandatory, even if there's a default namespace
                var nsmgr = new XmlNamespaceManager(xmlDoc.NameTable);
                nsmgr.AddNamespace("ns", xmlDoc.DocumentElement!.NamespaceURI);
                var properties = xmlDoc.DocumentElement.SelectSingleNode("//ns:Properties", nsmgr);

                var pkgDispName = FirstValidName(package.DisplayName);
                string displayNameExtracted = pkgDispName;
                string displayNameRes = null;
                if (string.IsNullOrEmpty(displayNameExtracted))
                {
                    displayNameRes = properties!.SelectSingleNode("ns:DisplayName/text()", nsmgr)?.Value;
                    displayNameExtracted = ExtractDisplayName(installPath, package.Id.Name, displayNameRes)
                                           ?? (externalPath != null ? ExtractDisplayName(externalPath, package.Id.Name, displayNameRes) : null);
                }

                var logoPathRes = properties!.SelectSingleNode("ns:Logo/text()", nsmgr)?.Value;
                var logoPathExtracted = !string.IsNullOrEmpty(logoPathRes)
                    ? ExtractDisplayIcon(installPath, logoPathRes) ?? (externalPath != null ? ExtractDisplayIcon(externalPath, logoPathRes) : null)
                    : null;

                var pkgPubName = FirstValidName(package.PublisherDisplayName);
                string publisherDisplayNameExtracted = pkgPubName;
                if (string.IsNullOrEmpty(publisherDisplayNameExtracted))
                {
                    var publisherDisplayNameRes = properties.SelectSingleNode("ns:PublisherDisplayName/text()", nsmgr)?.Value;
                    publisherDisplayNameExtracted = ExtractDisplayName(installPath, package.Id.Name, publisherDisplayNameRes)
                                           ?? (externalPath != null ? ExtractDisplayName(externalPath, package.Id.Name, publisherDisplayNameRes) : null);
                }

                var isCoreSystemPkg = IsProtectedPackage(package);

                return new App(
                    fullName: package.Id.FullName,
                    displayName: FirstValidName(displayNameExtracted, displayNameRes, package.DisplayName) ?? package.InstalledLocation.DisplayName,
                    publisherDisplayName: FirstValidName(publisherDisplayNameExtracted, package.PublisherDisplayName) ?? "",
                    logo: logoPathExtracted,
                    installedLocation: installPath,
                    isProtected: isCoreSystemPkg);
            }
            catch (SystemException exception)
            {
                Console.Error.WriteLine(exception.Message);
                return null;
            }
        }

        private static bool IsCriticalInboxStorePackage(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName)) return true;
            string[] prefixes =
            {
                "Microsoft.WindowsStore",
                "Microsoft.DesktopAppInstaller",
                "Microsoft.StorePurchaseApp",
                "Microsoft.SecHealthUI",
                "Microsoft.VCLibs",
                "Microsoft.UI.Xaml",
                "Microsoft.NET.Native",
                "Microsoft.WindowsAppRuntime",
                "Microsoft.Services.Store.Engagement",
                "Microsoft.AAD.BrokerPlugin",
                "Microsoft.AccountsControl",
                "Microsoft.Windows.ShellExperienceHost",
                "Microsoft.Windows.StartMenuExperienceHost",
                "Microsoft.Windows.CloudExperienceHost",
                "Microsoft.Windows.Search",
                "Microsoft.Windows.Cortana",
                "Microsoft.Windows.SecHealthUI",
                "Microsoft.LockApp",
                "MicrosoftWindows.Client."
            };
            return prefixes.Any(p => packageName.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        private static string FirstValidName(params string[] names)
        {
            return names.FirstOrDefault(s => !string.IsNullOrEmpty(s) && !s.StartsWith("ms-resource:"));
        }

        private static string TryGetAppManifest(Package package)
        {
            try
            {
                var file = Path.Combine(package.InstalledLocation.Path, "AppxManifest.xml");
                if (!File.Exists(file)) return null;
                var manifestContents = File.ReadAllText(file);
                return string.IsNullOrWhiteSpace(manifestContents) ? null : manifestContents;
            }
            catch (SystemException exception)
            {
                Console.Error.WriteLine(exception.Message);
                return null;
            }
        }

        private static string ExtractDisplayIcon(string appDir, string iconDir)
        {
            if (Path.IsPathRooted(iconDir) || iconDir.Contains(':') || iconDir.Split('\\', '/').Contains(".."))
                return null;
            var logo = Path.Combine(appDir, iconDir);
            if (File.Exists(logo))
                return logo;

            logo = Path.Combine(appDir, Path.ChangeExtension(logo, "scale-100.png"));
            if (File.Exists(logo))
                return logo;

            var localized = Path.Combine(Path.Combine(appDir, "en-us"), iconDir);
            localized = Path.Combine(appDir, Path.ChangeExtension(localized, "scale-100.png"));
            return File.Exists(localized) ? localized : null;
        }

        /// <summary>
        ///     Grabs display name from resources if necessary.
        /// </summary>
        /// <param name="appDir">package.InstalledLocation.Path</param>
        /// <param name="packageName">Package.Id.Name</param>
        /// <param name="displayName">Application.VisualElements.DisplayName</param>
        private static string ExtractDisplayName(string appDir, string packageName, string displayName)
        {
            if (!Uri.TryCreate(displayName, UriKind.Absolute, out var uri))
                return displayName;

            var priPath = Path.Combine(appDir, "resources.pri");
            var resource = $"ms-resource://{packageName}/resources/{uri.Segments.Last()}";
            var name = NativeMethods.ExtractStringFromPriFile(priPath, resource)?.Trim();
            if (!string.IsNullOrEmpty(name))
                return name;

            var res = string.Concat(uri.Segments.Skip(1));
            resource = $"ms-resource://{packageName}/{res}";
            name = NativeMethods.ExtractStringFromPriFile(priPath, resource)?.Trim();
            if (!string.IsNullOrEmpty(name))
                return name;

            name = NativeMethods.ExtractStringFromPriFile(priPath, displayName)?.Trim();
            if (!string.IsNullOrEmpty(name))
                return name;

            return null;
        }

        private static class NativeMethods
        {
            [DllImport("shlwapi.dll", BestFitMapping = false, CharSet = CharSet.Unicode, ExactSpelling = true,
                SetLastError = false, ThrowOnUnmappableChar = true)]
            private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf,
                IntPtr ppvReserved);

            internal static string ExtractStringFromPriFile(string pathToPri, string resourceKey)
            {
                var sWin8ManifestString = $"@{{{pathToPri}? {resourceKey}}}";
                var outBuff = new StringBuilder(1024);
                SHLoadIndirectString(sWin8ManifestString, outBuff, outBuff.Capacity, IntPtr.Zero);
                return outBuff.ToString();
            }
        }
    }
}

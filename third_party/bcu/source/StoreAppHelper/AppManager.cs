/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): fall back to current-user PackageManager query when non-elevated; use Package.DisplayName directly and parallelize package metadata extraction; add bounded uninstall wait timeout and protect framework/resource/core system Store packages.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Management.Deployment;
using Klocman;
using System.Xml;

namespace StoreAppHelper
{
    public static class AppManager
    {
        public static void UninstallApp(string fullName)
        {
            var packageManager = new PackageManager();

            var deploymentOperation = packageManager.RemovePackageAsync(fullName);

            var opCompletedEvent = new ManualResetEvent(false);
            deploymentOperation.Completed += (info, status) => opCompletedEvent.Set();

            Console.WriteLine($"Uninstalling \"{fullName}\"");

            if (!opCompletedEvent.WaitOne(TimeSpan.FromMinutes(10)))
            {
                try { deploymentOperation.Cancel(); } catch { }
                Console.WriteLine(@"Uninstallation timed out");
                throw new TimeoutException("Store app removal timed out after 10 minutes.");
            }

            // Check the status of the operation
            switch (deploymentOperation.Status)
            {
                case AsyncStatus.Error:
                    var deploymentResult = deploymentOperation.GetResults();
                    Console.WriteLine(@"Error code: {0}", deploymentOperation.ErrorCode);
                    Console.WriteLine(@"Error text: {0}", deploymentResult.ErrorText);
                    throw new IOException(deploymentResult.ErrorText);

                case AsyncStatus.Canceled:
                    Console.WriteLine(@"Uninstallation was cancelled");
                    throw new OperationCanceledException();

                case AsyncStatus.Completed:
                    Console.WriteLine(@"Uninstallation completed successfully");
                    return;

                default:
                    Console.WriteLine(@"Invalid status: {0}", deploymentOperation.Status);
                    throw new IOException();
            }
        }

        public static IEnumerable<App> QueryApps()
        {
            var packageManager = new PackageManager();
            IEnumerable<Package> packages;
            try
            {
                var userSecurityId = WindowsIdentity.GetCurrent().User?.Value;
                packages = packageManager.FindPackagesForUserWithPackageTypes(userSecurityId, PackageTypes.Main).ToList();
            }
            catch (UnauthorizedAccessException)
            {
                packages = packageManager.FindPackagesForUserWithPackageTypes(string.Empty, PackageTypes.Main).ToList();
            }

            var activePackages = packages
                .Where(p => !p.Status.Disabled && !p.Status.NotAvailable)
                .ToList();

            return activePackages
                .AsParallel()
                .WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount, 4, 8))
                .Select(TryCreateAppFromPackage)
                .Where(r => r != null)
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

                var xmlDoc = new XmlDocument();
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

                var isCoreSystemPkg =
                    package.SignatureKind == PackageSignatureKind.System ||
                    package.IsFramework ||
                    package.IsResourcePackage ||
                    IsCriticalInboxStorePackage(package.Id.Name);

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
                LogWriter.WriteExceptionToLog(exception);
                return null;
            }
        }

        private static bool IsCriticalInboxStorePackage(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName)) return false;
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
                LogWriter.WriteExceptionToLog(exception);
                return null;
            }
        }

        private static string ExtractDisplayIcon(string appDir, string iconDir)
        {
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
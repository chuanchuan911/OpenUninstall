/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): bind quiet MSI commands to the registered action.
*/

using UninstallTools.Uninstaller;

namespace UninstallTools.Factory.InfoAdders
{
    public class MsiUninstallStringGenerator : IMissingInfoAdder
    {
        public void AddMissingInformation(ApplicationUninstallerEntry target)
        {
            if (target.UninstallerKind != UninstallerType.Msiexec ||
                !MsiCommandIdentity.TryRead(target, target.UninstallString, out var product))
                return;

            if (string.IsNullOrEmpty(target.QuietUninstallString))
                target.QuietUninstallString = UninstallManager.GetMsiString(product,
                    MsiUninstallModes.QuietUninstall);
        }

        public string[] RequiredValueNames { get; } = {
            nameof(ApplicationUninstallerEntry.UninstallerKind),
            nameof(ApplicationUninstallerEntry.UninstallString)
        };

        public bool RequiresAllValues { get; } = true;
        public bool AlwaysRun { get; } = false;
        public string[] CanProduceValueNames { get; } = {
            nameof(ApplicationUninstallerEntry.QuietUninstallString)
        };
        public InfoAdderPriority Priority { get; } = InfoAdderPriority.Normal;
    }
}

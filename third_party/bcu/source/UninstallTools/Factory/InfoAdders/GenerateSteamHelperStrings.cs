/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): never emit destructive SteamHelper /silent commands that kill Steam.exe and bypass rollback.
    Modified by OpenUninstall (2026): rebuild interactive commands exclusively from canonical Steam identities.
*/

namespace UninstallTools.Factory.InfoAdders
{
    public class GenerateSteamHelperStrings : IMissingInfoAdder
    {
        public void AddMissingInformation(ApplicationUninstallerEntry target)
        {
            if (target.UninstallerKind != UninstallerType.Steam) return;
            target.QuietUninstallString = null;
            target.UninstallString = SteamFactory.TryGetAppId(target.RatingId, out var id)
                ? $"\"{SteamFactory.SteamHelperPath}\" uninstall {id}"
                : null;
            if (!target.UninstallPossible) target.UninstallerFullFilename = target.UninstallerLocation = null;
        }

        public string[] RequiredValueNames { get; } = {
            nameof(ApplicationUninstallerEntry.UninstallerKind),
            nameof(ApplicationUninstallerEntry.RatingId)
        };
        public bool RequiresAllValues { get; } = true;
        public bool AlwaysRun { get; } = true;

        public string[] CanProduceValueNames { get; } = {
            nameof(ApplicationUninstallerEntry.UninstallString),
            nameof(ApplicationUninstallerEntry.QuietUninstallString)
        };
        public InfoAdderPriority Priority { get; } = InfoAdderPriority.RunLast;
    }
}
/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): verify the startup command belongs to the private installation tree.
    Modified by OpenUninstall (2026): require the original identity and a directly owned executable.
*/

using System.Collections.Generic;
using System.Linq;
using UninstallTools.Junk.Containers;
using UninstallTools.Properties;
using UninstallTools.Startup.Normal;

namespace UninstallTools.Junk.Finders.Misc
{
    public sealed class StartupJunk : JunkCreatorBase
    {
        public override string CategoryName => Localisation.Junk_Startup_GroupName;

        public override IEnumerable<IJunkResult> FindJunk(ApplicationUninstallerEntry target)
        {
            if (target.StartupEntries == null)
                return Enumerable.Empty<IJunkResult>();

            return target.StartupEntries.OfType<StartupEntry>()
                .Where(x => !x.Disabled && x.StillExists() && OwnsPath(target, x.CommandFilePath))
                .Select(x => (IJunkResult)new StartupJunkNode(x, target, this));
        }
    }
}

/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): bind startup ownership to the original command and link contents.
*/

using System;
using System.IO;
using System.Security.Cryptography;
using Klocman.Resources;
using Klocman.Tools;
using Microsoft.Win32;
using UninstallTools.Junk;

namespace UninstallTools.Startup.Normal
{
    /// <summary>
    ///     Starup entries stored in Startup folders and Run/RunOnce registry keys
    /// </summary>
    public sealed class StartupEntry : StartupEntryBase
    {
        internal bool AllUsersStore;
        internal bool DisabledStore;
        private sealed record Identity(string Parent, string Name, RegistryValueKind Kind, string Data, string Command);
        private readonly Identity _original;

        internal StartupEntry(StartupPointData dataPoint, string fileName, string targetString)
        {
            AllUsersStore = dataPoint.AllUsers;
            IsRegKey = dataPoint.IsRegKey;
            IsRunOnce = dataPoint.IsRunOnce;
            EntryLongName = fileName;
            ParentShortName = dataPoint.Name;
            ParentLongName = dataPoint.Path?.TrimEnd('\\');

            _original = ReadIdentity();
            Command = targetString ?? _original?.Command ?? string.Empty;

            if (!string.IsNullOrEmpty(EntryLongName))
                ProgramName = IsRegKey ? EntryLongName : Path.GetFileNameWithoutExtension(EntryLongName);

            if (!string.IsNullOrEmpty(Command))
            {
                // Keep legacy display associations. Only an exact direct executable
                // can pass Matches and be offered for removal.
                CommandFilePath = DirectExecutable(Command, IsRegKey) ?? ProcessCommandString(Command);

                if (CommandFilePath != null)
                    FillInformationFromFile(CommandFilePath);

                if (string.IsNullOrEmpty(ProgramName))
                    ProgramName = ProgramNameTrimmed;
            }

            if (string.IsNullOrEmpty(ProgramName))
                ProgramName = Command.Length > 0 ? Command : dataPoint.Name ?? CommonStrings.Unknown;
            if (string.IsNullOrEmpty(ProgramNameTrimmed))
                ProgramNameTrimmed = StringTools.StripStringFromVersionNumber(ProgramName);
        }

        /// <summary>
        ///     True if the entry is not processed during startup.
        ///     It is stored in the backup reg key and optionally backup directory if it's a link file.
        /// </summary>
        public override bool Disabled
        {
            get { return DisabledStore; }
            set
            {
                if (value != DisabledStore)
                {
                    if (value)
                    {
                        StartupEntryManager.Disable(this);
                    }
                    else
                    {
                        StartupEntryManager.Enable(this);
                    }

                    DisabledStore = value;
                }
            }
        }

        /// <summary>
        ///     True if this entry is executed during logon of all users, false if it is only for the current user.
        /// </summary>
        public bool AllUsers
        {
            get { return AllUsersStore; }
            set
            {
                if (AllUsersStore != value)
                {
                    StartupEntryManager.SetAllUsers(this, value);
                }
            }
        }

        /// <summary>
        ///     True if entry is a registry value, false if it's a link file
        /// </summary>
        public bool IsRegKey { get; internal set; }

        /// <summary>
        ///     True if the entry will be removed after running
        /// </summary>
        public bool IsRunOnce { get; internal set; }

        /// <summary>
        ///     Filename of the link (with extension), or name of the registry value.
        /// </summary>
        public override string EntryLongName { get; protected set; }

        /// <summary>
        ///     Full path to the link file backup
        /// </summary>
        internal string BackupPath { get; set; }

        /// <summary>
        ///     Delete this startup entry from the system
        /// </summary>
        public override void Delete()
        {
            StartupEntryManager.Delete(this);
        }

        // A shell link already supplies a single path. For Run values, never infer a
        // missing quote or look in arguments for a path belonging to another program.
        private static string DirectExecutable(string command, bool registry)
        {
            if (string.IsNullOrWhiteSpace(command) || command.IndexOfAny(['\0', '\r', '\n']) >= 0) return null;
            var path = command;
            if (registry)
            {
                var text = command.TrimStart(' ', '\t');
                if (text.StartsWith('"'))
                {
                    var end = text.IndexOf('"', 1);
                    if (end < 2 || (end + 1 < text.Length && text[end + 1] is not (' ' or '\t'))) return null;
                    path = text[1..end];
                }
                else
                {
                    var end = text.IndexOfAny([' ', '\t']);
                    path = end < 0 ? text : text[..end];
                }
            }
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !path.Contains('%') &&
                   path.Trim() == path ? JunkPath.Normalize(path) : null;
        }

        private Identity RegistryIdentity(RegistryValueKind kind, string raw)
        {
            if (string.IsNullOrEmpty(raw) || kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
                return null;
            var command = kind == RegistryValueKind.ExpandString ? Environment.ExpandEnvironmentVariables(raw) : raw;
            return new Identity(ParentLongName, EntryLongName, kind, raw, command);
        }

        private Identity ReadIdentity()
        {
            try
            {
                if (IsRegKey)
                {
                    using var key = RegistryTools.OpenRegistryKey(ParentLongName);
                    if (key == null) return null;
                    var kind = key.GetValueKind(EntryLongName);
                    if (key.GetValue(EntryLongName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw ||
                        key.GetValueKind(EntryLongName) != kind)
                        return null;
                    return RegistryIdentity(kind, raw);
                }

                var path = FullLongName;
                if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !JunkPath.IsLocalTree(new FileInfo(path)))
                    return null;
                // Deny writers and renames throughout resolution and hashing. GetPath
                // omits link arguments, so comparing just the resolved path is unsafe.
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // Bound work on disguised files and reject possible truncation at
                // the end of WindowsTools.ResolveShortcut's MAX_PATH buffer.
                if (file.Length > 4 * 1024 * 1024) return null;
                var target = WindowsTools.ResolveShortcut(path);
                if (string.IsNullOrEmpty(target) || target.Length >= 259) return null;
                return new Identity(ParentLongName, EntryLongName, RegistryValueKind.Unknown,
                    Convert.ToHexString(SHA256.HashData(file)), target);
            }
            catch (SystemException)
            {
                return null;
            }
        }

        private bool Matches(Identity current) =>
            !Disabled && current != null && current == _original && Command == current.Command &&
            CommandFilePath != null && CommandFilePath == DirectExecutable(current.Command, IsRegKey);

        // The host validates the same unexpanded value it will fingerprint for deletion.
        public bool MatchesRegistryValue(RegistryValueKind kind, string raw) =>
            IsRegKey && Matches(RegistryIdentity(kind, raw));

        public override bool StillExists()
        {
            if (!Disabled) return Matches(ReadIdentity());
            try { return StartupEntryManager.DisableFunctions.StillExists(this); }
            catch (SystemException) { return false; }
        }

        //TODO temporary hack
        internal void SetParentFancyName(string newValue)
        {
            ParentShortName = newValue;
        }

        //TODO temporary hack
        internal void SetParentLongName(string newValue)
        {
            ParentLongName = newValue;
        }

        /// <summary>
        ///     $"{ProgramName} | {Company} | {ParentLongName} | {Command}"
        /// </summary>
        public override string ToLongString()
        {
            return $"{ProgramName} | {Company} | {ParentLongName} | {Command}";
        }

        public override void CreateBackup(string backupPath)
        {
            StartupEntryManager.CreateBackup(this, backupPath);
        }
    }
}

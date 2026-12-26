/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): reject silent and ambiguous commands, filter duplicate manifests, distinguish timeout and failure.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Globalization;
using Klocman;
using Microsoft.Win32.Interop;

namespace SteamHelper
{
    internal static class Program
    {
        private static QueryType _queryType = QueryType.None;
        private static bool _infoSwitch;
        private static int _appId;

        /// <summary>
        /// Return codes:
        /// 0 - The operation completed successfully.
        /// 1460 - The Steam client timed out.
        /// 1627 - The operation failed.
        /// 1223 - The operation was canceled by the user.
        /// 
        /// Commands
        /// u[ninstall] AppID                - Uninstall a Steam App
        /// i[nfo] AppID                      - Show information about a Steam App
        /// l[ist]                            - List all detected Steam App ID's
        /// l[ist] /i[nfo]                    - List information about all detected Steam Apps
        /// steam                             - Show Steam install location
        /// </summary>                        
        private static int Main(string[] args)
        {
            try
            {
                try { Console.OutputEncoding = Encoding.Unicode; }
                catch (IOException) { /*Old .NET v4 without support for unicode output*/ }

                ProcessCommandlineArguments(args);

                switch (_queryType)
                {
                    case QueryType.GetInfo:
                        var appInfo = SteamApplicationInfo.FromAppId(_appId);
                        foreach (var property in typeof(SteamApplicationInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                            Console.WriteLine("{0} - {1}", property.Name, property.GetValue(appInfo, null) ?? "N/A");
                        break;

                    case QueryType.Uninstall:
                        SteamUninstaller.UninstallSteamApp(SteamApplicationInfo.FromAppId(_appId));
                        break;

                    case QueryType.List:
                        var query = SteamInstallation.Instance.SteamAppsLocations
                            .SelectMany(directory => new DirectoryInfo(directory).EnumerateFiles("appmanifest_*.acf"))
                            .Select(file => SteamApplicationInfo.FromAppManifest(file, file.Directory))
                            .Where(info => info != null)
                            .GroupBy(info => info.AppId)
                            .Where(group => group.Count() == 1)
                            .OrderBy(group => group.Key);
                        foreach (var group in query)
                            Console.WriteLine(_infoSwitch ? HelperTools.ObjectToConsoleOutput(group.Single()) :
                                group.Key.ToString(CultureInfo.InvariantCulture));
                        break;

                    case QueryType.SteamDir:
                        Console.WriteLine(SteamInstallation.Instance.InstallationDirectory);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(_queryType), _queryType, null);
                }
            }
            catch (OperationCanceledException)
            {
                return (int)ResultWin32.ERROR_CANCELLED;
            }
            catch (TimeoutException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return (int)ResultWin32.ERROR_TIMEOUT;
            }
            catch (FormatException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return (int)ResultWin32.ERROR_BAD_ARGUMENTS;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return (int)ResultWin32.ERROR_FUNCTION_FAILED;
            }
            return (int)ResultWin32.ERROR_SUCCESS;
        }

        private static void ProcessCommandlineArguments(IEnumerable<string> args)
        {
            _appId = 0;
            _queryType = QueryType.None;
            _infoSwitch = false;
            foreach (var arg in args)
            {
                switch (arg.ToLowerInvariant())
                {
                    case @"u":
                    case @"uninstall":
                        if (_queryType != QueryType.None) throw new FormatException(@"Multiple commands specified");
                        _queryType = QueryType.Uninstall;
                        break;

                    case @"i":
                    case @"info":
                        if (_queryType != QueryType.None) throw new FormatException(@"Multiple commands specified");
                        _queryType = QueryType.GetInfo;
                        break;

                    case @"/i":
                    case @"/info":
                        if (_queryType != QueryType.List) throw new FormatException(@"/info must follow the list command");
                        _infoSwitch = true;
                        break;

                    case @"/s":
                    case @"/silent":
                        throw new FormatException("Only interactive Steam uninstall is supported.");

                    case @"l":
                    case @"list":
                        if (_queryType != QueryType.None) throw new FormatException(@"Multiple commands specified");
                        _queryType = QueryType.List;
                        break;

                    case @"steam":
                        if (_queryType != QueryType.None) throw new FormatException(@"Multiple commands specified");
                        _queryType = QueryType.SteamDir;
                        break;

                    default:
                        if (_appId != default(int)) throw new FormatException(@"Multiple AppIDs specified");
                        if ((_queryType != QueryType.Uninstall && _queryType != QueryType.GetInfo) ||
                            !int.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out _appId) ||
                            _appId <= 0 || arg != _appId.ToString(CultureInfo.InvariantCulture)) throw new FormatException($@"Unknown argument: {arg}");
                        break;
                }
            }

            if (_queryType == QueryType.None)
                throw new FormatException(@"No commands specified");

            if (_queryType != QueryType.List
                && _queryType != QueryType.SteamDir
                && _appId == default(int))
                throw new FormatException(@"No AppID specified");
        }

        private enum QueryType
        {
            None,
            Uninstall,
            GetInfo,
            List,
            SteamDir
        }
    }
}
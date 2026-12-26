/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): report timeout, protection and cancellation distinctly and never parse success from exception text.
    Modified by OpenUninstall (2026): finish each successful query with its record count.
*/

using System;
using System.IO;
using Klocman;
using Microsoft.Win32.Interop;

namespace StoreAppHelper
{
    internal static class Program
    {
        [MTAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 0)
                return (int)ResultWin32.ERROR_BAD_ARGUMENTS;

            HelperTools.SetupEncoding();

            if (args.Length == 1 && string.Equals(args[0], @"/query", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var result = AppManager.QueryApps();
                    var count = 0;
                    foreach (var app in result)
                    {
                        Console.WriteLine(HelperTools.ObjectToConsoleOutput(app));
                        count++;
                    }
                    Console.WriteLine(FormattableString.Invariant($"#OU-Store-v1 {count}"));
                    return (int)ResultWin32.ERROR_SUCCESS;
                }
                catch (IOException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return ex.HResult != 0 ? ex.HResult : (int)ResultWin32.ERROR_FUNCTION_FAILED;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return (int)ResultWin32.ERROR_FUNCTION_FAILED;
                }
            }

            if (args.Length == 2 && string.Equals(args[0], @"/uninstall", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    AppManager.UninstallApp(args[1]);
                    return (int)ResultWin32.ERROR_SUCCESS;
                }
                catch (OperationCanceledException)
                {
                    return (int)ResultWin32.ERROR_CANCELLED;
                }
                catch (TimeoutException)
                {
                    return (int)ResultWin32.ERROR_TIMEOUT;
                }
                catch (UnauthorizedAccessException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return (int)ResultWin32.ERROR_ACCESS_DENIED;
                }
                catch (IOException ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return ex.HResult != 0 ? ex.HResult : (int)ResultWin32.ERROR_FUNCTION_FAILED;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return (int)ResultWin32.ERROR_FUNCTION_FAILED;
                }
            }

            return (int)ResultWin32.ERROR_BAD_ARGUMENTS;
        }
    }
}

/*
    Copyright (c) 2018 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): make the helper query-only and explicitly report unsupported removal.
*/

using System;
using System.IO;
using Klocman;
using Microsoft.Win32.Interop;

namespace OculusHelper
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 0)
                return (int)ResultWin32.ERROR_BAD_ARGUMENTS;

            HelperTools.SetupEncoding();

            if (args.Length == 1 && string.Equals(args[0], @"/query", StringComparison.OrdinalIgnoreCase))
                try
                {
                    var result = OculusManager.QueryOculusApps();
                    foreach (var app in result)
                        Console.WriteLine(HelperTools.ObjectToConsoleOutput(app));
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

            if (args.Length == 2 && string.Equals(args[0], @"/uninstall", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Automatic Oculus removal is unsupported. Please uninstall manually in the official Meta Quest / Oculus client.");
                return (int)ResultWin32.ERROR_NOT_SUPPORTED;
            }

            return (int)ResultWin32.ERROR_BAD_ARGUMENTS;
        }
    }
}
# Third-party licenses and attributions

OpenUninstall's own license is in `LICENSE`. Each third-party component retains
its own terms. The filenames below are relative to `notices/` in the portable
distribution and `third_party/notices/` in the source tree, unless stated otherwise.
The root `NOTICE` lists OpenUninstall's changes to the vendored engine.

## Bulk Crap Uninstaller

[BCUninstaller](https://github.com/Klocman/Bulk-Crap-Uninstaller) v6.3
(recorded upstream revision `2e53fc13`), Marcin Szeniak (Klocman) and contributors.
The BCU license is Apache-2.0. See `third_party/bcu/Licence.txt` in the source
tree or `BCU-LICENSE.txt` at the root of the portable distribution. The upstream
`third_party/bcu/NOTICE` is reproduced in `BCU-NOTICE.txt`.

| Compiled component | Use in OpenUninstall |
| --- | --- |
| KlocTools | Shared Windows, file, registry, icon and localization utilities. The headless build retains exception reporting from PremadeDialogs. |
| UninstallTools | Application discovery, startup inventory, uninstall dispatch and leftover scanning. Legacy editors and startup windows are excluded. |
| StoreAppHelper | Current-user Store package lookup and checked removal. |
| SteamHelper | Steam game lookup and interactive removal through the Steam client. |
| OculusHelper | Local manifest lookup. Removal is left to the official client. |

All five projects compile the shared `HelperTools` files and `GlobalAssemblyInfo.cs`.
The two libraries include localized resources. BCU's `AboutBox.cs` credits
Marcin Szeniak, MFM Dawdeh, Richard Kahl, Dieter Hummel, Thomas Werk, buglocker,
MS-PC2, Freddynic159, Emilio J. Grao, Thierry Delaunay, Orphée V., Phoenix
(Döbröntei Sándor), Luca Carrabba, KKbion, ptrsk, Jaap Kramer, Artur Álvaro
Pereira, Silvio Corral, wvxwxvw, Kommprog, Jadran Rudec, @glecas, Harun Güngör,
@DogancanYr, Serhii Horoshko, wanwanvxt / Vũ Xuân Trường, cc713 and Henryliu880922
for translations.

### Additional credits in compiled sources

Paths in this section are relative to `third_party/bcu/source/`. These are the
credits and references recorded in those files. Some identify a source without
including separate license terms.

| File | Credit or source |
| --- | --- |
| `HelperTools/ResultWin32.cs` | [pinvoke.net WINERROR](https://www.pinvoke.net/default.aspx/Constants/WINERROR.html), NABU Project, Microsoft.Win32.Interop Library, Copyright © 2005, adontz. |
| `KlocTools/Tools/Sift4.cs` | Sift4 algorithm by [Siderite](https://siderite.blogspot.com/2014/11/super-fast-and-accurate-string-distance.html#at2217133354). |
| `KlocTools/Extensions/ParentProcessUtilities.cs` | Simon Mourier, [Stack Overflow answer 3346055](https://stackoverflow.com/a/3346055/4309247). |
| `KlocTools/Extensions/WebExtensions.cs` and `KlocTools/Tools/DrawingTools.cs` | Stack Overflow answers [30049848](http://stackoverflow.com/a/30049848/4309247) and [21389253](http://stackoverflow.com/a/21389253/4309247), respectively. |
| `KlocTools/IO/Arguments.cs` | [C# argument parser](http://jake.ginnivan.net/c-sharp-argument-parser/). |
| `KlocTools/IO/SysRestore.cs` | [Creating System Restore Points using PInvoke](http://www.codeproject.com/Articles/38205/Creating-System-Restore-Points-using-PInvoke), CodeProject. |
| `KlocTools/Native/MsiWrapper.cs` | The MSIINSTALLCONTEXT declaration references [dotnet/pinvoke](https://github.com/dotnet/pinvoke/blob/d974353ca67c4b8e6009096bd3ab7e6f284ed11d/src/Msi/Msi%2BMSIINSTALLCONTEXT.cs). |

The Steam and Store helper projects embed their respective `steam.ico` and
`icon.ico` from the BCU tree. Separate icon terms were not identified in the
local material.

## Windows and .NET components in the portable distribution

| Package | Files or role | Attribution and supplied material |
| --- | --- | --- |
| Microsoft.Web.WebView2 1.0.2903.40 | Core, WinForms and WPF assemblies, plus x86, x64 and arm64 loaders | Microsoft Corporation. See `Microsoft.Web.WebView2-LICENSE.txt` and `Microsoft.Web.WebView2-NOTICE.txt`, including the ANTLR and StringTemplate notices. |
| TaskScheduler 2.12.2 | Microsoft.Win32.TaskScheduler and its language resources | [David Hall](https://github.com/dahall/taskscheduler), Copyright © 2002-2025. MIT as declared in `TaskScheduler.nuspec.txt`. See the MIT terms below. |
| Microsoft.Windows.SDK.NET.Ref 10.0.18362.56 | Microsoft.Windows.SDK.NET.dll and WinRT.Runtime.dll (C#/WinRT, assembly 2.2.0.0) | © Microsoft Corporation. All rights reserved. `Microsoft.Windows.SDK.NET.Ref.nuspec.txt` points to the [Windows SDK license](https://aka.ms/WinSDKLicenseURL). `Microsoft.Windows.SDK.NET.Ref.RuntimeList.txt` identifies both files. The package contains no standalone license text. |
| System.Management 8.0.0 | WMI, including the Windows runtime implementation | .NET Foundation and Contributors, MIT. See `System.Management-LICENSE.txt` and `System.Management-THIRD-PARTY-NOTICES.txt`. |
| System.Diagnostics.EventLog 8.0.1 | Event logging dependency of TaskScheduler, including the Windows runtime implementation | .NET Foundation and Contributors, MIT. See `System.Diagnostics.EventLog-LICENSE.txt` and `System.Diagnostics.EventLog-THIRD-PARTY-NOTICES.txt`. |

The five x64 executables use .NET app hosts. The shared .NET 8 runtime,
Windows Desktop runtime and Microsoft Edge WebView2 Runtime are installed
separately. The WebView2 SDK files above accompany the application.

## Web interface

| Component | Attribution | Included file |
| --- | --- | --- |
| React 19.3.1 | Meta Platforms, Inc. and affiliates, MIT | `react-LICENSE.txt` |
| React DOM 19.3.1 | Meta Platforms, Inc. and affiliates, MIT | `react-dom-LICENSE.txt` |
| scheduler 0.28.0 | Meta Platforms, Inc. and affiliates, MIT | `scheduler-LICENSE.txt` |
| @tanstack/react-virtual 3.14.34 | Tanner Linsley, 2021-present, MIT | `tanstack-react-virtual-LICENSE.txt` |
| @tanstack/virtual-core 3.20.0 | Tanner Linsley, 2021-present, MIT | `tanstack-virtual-core-LICENSE.txt` |
| lucide-react 0.511.0 | Lucide Contributors 2022, ISC. Portions from Feather, Cole Bemis 2013-2022, MIT. | `lucide-react-LICENSE.txt` includes the Feather credit. See the MIT terms below. |
| Tailwind CSS 4.3.5 | Tailwind Labs, Inc., MIT. Generated styles. | `tailwindcss-LICENSE.txt` |
| Vite 6.4.6 | VoidZero Inc. and Vite contributors, 2019-present, MIT. Module preload polyfill. | `vite-LICENSE.txt` reproduces the full package license file, including notices for Vite's bundled dependencies. |

**MIT terms for TaskScheduler and Feather.** Read the respective copyright
credits above together with `MIT-terms.txt`. It reproduces the permission,
conditions and warranty disclaimer from the repository's MIT text. TaskScheduler
supplies an MIT expression and [license URL](https://licenses.nuget.org/MIT).
Lucide supplies the Feather credit and identifies MIT. Neither package includes
a separate upstream MIT file for that component.

## Other sources and development dependencies

The repository retains historical BCU projects and tools outside the five
compiled projects. The following paths are relative to `third_party/bcu/source/`.
These components are absent from the current portable build.

| Repository material | Recorded attribution |
| --- | --- |
| `ObjectListView/` | Phillip Piper, Copyright (C) 2006-2016, Bright Ideas Software. `ObjectListView.cs` states GNU GPL version 3 or later (GPL-3.0-or-later). The former startup window that referenced this library is excluded. |
| `NBug_custom/` | Teoman Soygul and contributors, MIT. See `NBug_custom/NBug_LICENSE.md` and individual file headers. |
| `PortableSettingsProvider/` | The Code Project Open License 1.02. The class header credits CodeChimp, HakanL and Marcin Szeniak. |
| `ScriptHelper/Tweaks.cs` | Portions based on [W4RH4WK/Debloat-Windows-10](https://github.com/W4RH4WK/Debloat-Windows-10/). The file retains the Beer-Ware License (revision 42) notice and contributor credits. |
| `SimpleTreeMap/SliceMaker.cs` | Cites [Implementing a TreeMap in C#](https://pascallaurin42.blogspot.com/2013/12/implementing-treemap-in-c.html). |
| `es.exe` | Everything Command Line Interface 1.1.0.30, Copyright © 2025 voidtools. |

xUnit 2.9.2 and xunit.runner.visualstudio 2.8.2 (Apache-2.0) are used for
development tests. The test projects and web development tools themselves
are excluded from the portable distribution. The dependency versions above
describe this build and do not establish the contents of earlier releases.

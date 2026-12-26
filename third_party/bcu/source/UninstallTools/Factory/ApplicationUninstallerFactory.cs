/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): support FastStartupMode to defer eager MSI component lookup and avoid redundant InfoAdder pass when ScanDrives is disabled.
    Modified by OpenUninstall (2026): coalesce duplicates in a single batch, isolate managed installations, restrict cache reuse to presentation.
    Modified by OpenUninstall (2026): report incomplete discovery sources to the caller after joining this scan's workers.
*/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Klocman.Extensions;
using Klocman.Forms.Tools;
using Klocman.IO;
using Klocman.Tools;
using UninstallTools.Factory.InfoAdders;
using UninstallTools.Properties;
using UninstallTools.Startup;

namespace UninstallTools.Factory
{
    public static class ApplicationUninstallerFactory
    {
        private static readonly InfoAdderManager InfoAdder = new();

        public static IList<ApplicationUninstallerEntry> GetUninstallerEntries(ListGenerationProgress.ListGenerationCallback callback)
            => GetUninstallerEntries(callback, null);

        /// <summary>
        /// Report each incomplete inventory source once on the calling thread. Its surviving entries
        /// remain available for display, but their absence cannot establish a successful removal.
        /// </summary>
        public static IList<ApplicationUninstallerEntry> GetUninstallerEntries(ListGenerationProgress.ListGenerationCallback callback,
            Action<Type> onIncomplete)
            => CollectInventory(record => Scan(callback, record), onIncomplete);

        private static IList<ApplicationUninstallerEntry> CollectInventory(
            Func<Action<Type>, IList<ApplicationUninstallerEntry>> discover, Action<Type> onIncomplete)
        {
            if (onIncomplete == null) return discover(null);
            var incomplete = new ConcurrentDictionary<Type, byte>();
            var rows = discover(source => incomplete.TryAdd(source, 0));
            foreach (var source in incomplete.Keys)
                onIncomplete(source);
            return rows;
        }

        private static IList<ApplicationUninstallerEntry> Scan(ListGenerationProgress.ListGenerationCallback callback, Action<Type> record)
        {
            const int totalStepCount = 8;
            var currentStep = 1;

            var concurrentFactory = new ConcurrentApplicationFactory(progress => GetMiscUninstallerEntries(progress,
                GetFactoryTypes(), UninstallToolsGlobalConfig.FastStartupMode, record));

            try
            {
                // Find msi products ---------------------------------------------------------------------------------------
                var msiProgress = new ListGenerationProgress(currentStep++, totalStepCount, Localisation.Progress_MSI);
                callback(msiProgress);
                var msiGuidCount = 0;
                var msiProducts = MsiTools.MsiEnumProducts().DoForEach(x =>
                {
                    msiProgress.Inner = new ListGenerationProgress(0, -1, string.Format(Localisation.Progress_MSI_sub, ++msiGuidCount));
                    callback(msiProgress);
                }).ToList();

                // Run some factories in a separate thread -----------------------------------------------------------------
                concurrentFactory.Start();
                // Start populating lookups now before they are needed since they can take a few seconds
                if (!UninstallToolsGlobalConfig.FastStartupMode)
                    Task.Run(MsiTools.InitLookups);

                // Find stuff mentioned in registry ------------------------------------------------------------------------
                IList<ApplicationUninstallerEntry> registryResults;
                if (UninstallToolsGlobalConfig.ScanRegistry)
                {
                    var regProgress = new ListGenerationProgress(currentStep++, totalStepCount,
                        Localisation.Progress_Registry);
                    callback(regProgress);

                    var registryFactory = new RegistryFactory(msiProducts);
                    registryResults = ReadFactory(registryFactory, report =>
                    {
                        regProgress.Inner = report;
                        callback(regProgress);
                    }, record);

                    // Fill in install llocations for DirectoryFactory to improve speed and quality of results
                    if (UninstallToolsGlobalConfig.ScanDrives || !UninstallToolsGlobalConfig.FastStartupMode)
                    {
                        if (UninstallToolsGlobalConfig.UninstallerFactoryCache != null)
                            ApplyCache(registryResults, UninstallToolsGlobalConfig.UninstallerFactoryCache);

                        var installLocStep = currentStep++;
                        var installLocAddProgress = new ListGenerationProgress(installLocStep, totalStepCount, Localisation.Progress_GatherUninstallerInfo);
                        callback(installLocAddProgress);

                        FactoryThreadedHelpers.GenerateMissingInformation(registryResults, InfoAdder, null, true, report =>
                        {
                            callback(new ListGenerationProgress(installLocStep, totalStepCount, Localisation.Progress_GatherUninstallerInfo)
                            {
                                Inner = report
                            });
                        });
                    }
                    else
                    {
                        currentStep++;
                    }
                }
                else
                {
                    registryResults = new List<ApplicationUninstallerEntry>();
                }

                // Look for entries on drives, based on info in registry. ----------------------------------------------------
                // Will introduce duplicates to already detected stuff. Need to check for duplicates with other entries later.
                IList<ApplicationUninstallerEntry> driveResults;
                if (UninstallToolsGlobalConfig.ScanDrives)
                {
                    var driveProgress = new ListGenerationProgress(currentStep++, totalStepCount, Localisation.Progress_DriveScan);
                    callback(driveProgress);

                    var driveFactory = new DirectoryFactory(registryResults);
                    driveResults = ReadFactory(driveFactory, report =>
                    {
                        driveProgress.Inner = report;
                        callback(driveProgress);
                    }, record);
                }
                else
                {
                    driveResults = new List<ApplicationUninstallerEntry>();
                }

                // Join up with the thread ----------------------------------------------------------------------------------
                var miscProgress = new ListGenerationProgress(currentStep++, totalStepCount, Localisation.Progress_AppStores);
                callback(miscProgress);
                var otherResults = concurrentFactory.GetResults(callback, miscProgress);

                // Handle duplicate entries ----------------------------------------------------------------------------------
                var mergeProgress = new ListGenerationProgress(currentStep++, totalStepCount, Localisation.Progress_Merging);
                callback(mergeProgress);
                var mergedResults = registryResults.ToList();
                MergeResults(mergedResults, otherResults, report =>
                {
                    mergeProgress.Inner = report;
                    report.TotalCount *= 2;
                    report.Message = Localisation.Progress_Merging_Stores;
                    callback(mergeProgress);
                });
                // Make sure to merge driveResults last
                MergeResults(mergedResults, driveResults, report =>
                {
                    mergeProgress.Inner = report;
                    report.CurrentCount += report.TotalCount;
                    report.TotalCount *= 2;
                    report.Message = Localisation.Progress_Merging_Drives;
                    callback(mergeProgress);
                });

                // Fill in any missing information -------------------------------------------------------------------------
                if (UninstallToolsGlobalConfig.UninstallerFactoryCache != null)
                    ApplyCache(mergedResults, UninstallToolsGlobalConfig.UninstallerFactoryCache);

                var infoAddStep = currentStep++;
                var infoAddProgress = new ListGenerationProgress(infoAddStep, totalStepCount, Localisation.Progress_GeneratingInfo);
                callback(infoAddProgress);
                FactoryThreadedHelpers.GenerateMissingInformation(mergedResults, InfoAdder, msiProducts, false, report =>
                {
                    callback(new ListGenerationProgress(infoAddStep, totalStepCount, Localisation.Progress_GeneratingInfo)
                    {
                        Inner = report
                    });
                });

                // Cache missing information to speed up future scans
                if (UninstallToolsGlobalConfig.UninstallerFactoryCache != null)
                {
                    foreach (var entry in mergedResults)
                        UninstallToolsGlobalConfig.UninstallerFactoryCache.TryCacheItem(entry);

                    try
                    {
                        UninstallToolsGlobalConfig.UninstallerFactoryCache.Save();
                    }
                    catch (SystemException e)
                    {
                        Trace.WriteLine(@"Failed to save cache: " + e);
                    }
                }

                // Detect startups and attach them to uninstaller entries ----------------------------------------------------
                var startupsProgress = new ListGenerationProgress(currentStep, totalStepCount, Localisation.Progress_Startup);
                callback(startupsProgress);
                var startupEntries = new List<StartupEntryBase>();
                if (UninstallToolsGlobalConfig.FastStartupMode)
                {
                    var bags = new System.Collections.Concurrent.ConcurrentBag<IEnumerable<StartupEntryBase>>();
                    Parallel.ForEach(StartupManager.Factories, factory =>
                    {
                        try
                        {
                            bags.Add(factory.Value().ToList());
                        }
                        catch (Exception ex)
                        {
                            PremadeDialogs.GenericError(ex);
                        }
                    });
                    foreach (var bag in bags)
                        startupEntries.AddRange(bag);
                }
                else
                {
                    var i = 0;
                    foreach (var factory in StartupManager.Factories)
                    {
                        startupsProgress.Inner = new ListGenerationProgress(i++, StartupManager.Factories.Count, factory.Key);
                        callback(startupsProgress);
                        try
                        {
                            startupEntries.AddRange(factory.Value());
                        }
                        catch (Exception ex)
                        {
                            PremadeDialogs.GenericError(ex);
                        }
                    }
                }

                startupsProgress.Inner = new ListGenerationProgress(1, 1, Localisation.Progress_Merging);
                callback(startupsProgress);
                try
                {
                    AttachStartupEntries(mergedResults, startupEntries);
                }
                catch (Exception ex)
                {
                    PremadeDialogs.GenericError(ex);
                }

                return mergedResults;
            }
            finally
            {
                concurrentFactory.Dispose();
            }
        }

        /// <summary>
        /// Merge new results into the base list
        /// </summary>
        internal static void MergeResults(ICollection<ApplicationUninstallerEntry> baseEntries,
            ICollection<ApplicationUninstallerEntry> newResults, ListGenerationProgress.ListGenerationCallback progressCallback)
        {
            var progress = 0;
            foreach (var entry in newResults)
            {
                progressCallback?.Invoke(new ListGenerationProgress(progress++, newResults.Count, null));

                // A portable scan must not create a second uninstall route into a managed installation.
                if (entry.IsOrphaned && !ApplicationEntryTools.IsProvider(entry) &&
                    baseEntries.Any(x => ApplicationEntryTools.IsProvider(x) && !string.IsNullOrEmpty(x.InstallLocation) &&
                        (string.Equals(x.InstallLocation, entry.InstallLocation, StringComparison.OrdinalIgnoreCase) ||
                         ApplicationEntryTools.InDirectory(entry.InstallLocation, x.InstallLocation) ||
                         ApplicationEntryTools.InDirectory(x.InstallLocation, entry.InstallLocation)))) continue;

                var matchedEntry = baseEntries.Select(x => new { x, score = ApplicationEntryTools.AreEntriesRelated(x, entry) })
                    .Where(x => x.score >= 1)
                    .OrderByDescending(x => x.score)
                    .Select(x => x.x)
                    .FirstOrDefault();

                if (matchedEntry != null)
                {
                    InfoAdder.CopyMissingInformation(matchedEntry, entry);
                    continue;
                }

                // If the entry failed to match to anything, add it to the base results as new
                baseEntries.Add(entry);
            }
        }

        private static void ApplyCache(ICollection<ApplicationUninstallerEntry> baseEntries, ApplicationUninstallerFactoryCache cache)
        {
            var hits = 0;
            foreach (var entry in baseEntries)
            {
                var matchedEntry = cache.TryGetCachedItem(entry);
                // Cache is a presentation optimisation. Never restore a command, identity, location or junk.
                if (matchedEntry != null && entry.UninstallerKind == matchedEntry.UninstallerKind &&
                    entry.RegistryPath == matchedEntry.RegistryPath && entry.InstallLocation == matchedEntry.InstallLocation &&
                    entry.DisplayVersion == matchedEntry.DisplayVersion && entry.UninstallString == matchedEntry.UninstallString)
                {
                    entry.IconBitmap ??= matchedEntry.IconBitmap;
                    if (entry.EstimatedSize.GetKbSize() <= 0) entry.EstimatedSize = matchedEntry.EstimatedSize;
                    hits++;
                }
                else
                {
                    Debug.WriteLine("Cache miss: " + entry.DisplayName);
                }
            }
            Trace.WriteLine($@"Cache hits: {hits}/{baseEntries.Count}");
        }

        private static IEnumerable<Type> GetFactoryTypes()
        {
            // The best-effort extension search skips assemblies that fail to load. Never let that
            // turn a load failure in our own assembly into a scan without any built-in providers.
            var contract = typeof(IIndependantUninstallerFactory);
            var builtIn = contract.Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && contract.IsAssignableFrom(t));
            var extensions = AppDomain.CurrentDomain.GetAssemblies().Where(a => a != contract.Assembly).ToArray();
            return builtIn.Concat(ReflectionTools.GetTypesImplementingBase<IIndependantUninstallerFactory>(extensions))
                .Where(t => !t.ContainsGenericParameters);
        }

        private static IList<ApplicationUninstallerEntry> ReadFactory(IUninstallerFactory factory,
            ListGenerationProgress.ListGenerationCallback progress, Action<Type> record)
        {
            var source = factory.GetType();
            var progressFailed = false;
            void Report(ListGenerationProgress report)
            {
                try { progress(report); }
                catch { progressFailed = true; throw; }
            }

            IList<ApplicationUninstallerEntry> rows;
            try
            {
                var sw = Stopwatch.StartNew();
                rows = factory.GetUninstallerEntries(progress == null ? null : Report);
                Trace.WriteLine($"[Performance] Factory {source.Name} took {sw.ElapsedMilliseconds}ms to finish");
            }
            // Keep caller exceptions and the legacy registry/drive failure contract intact.
            catch (Exception ex) when (ex is not OperationCanceledException && !progressFailed &&
                (record != null || factory is IIndependantUninstallerFactory))
            {
                PremadeDialogs.GenericError(ex);
                rows = null;
            }

            if (rows == null || rows is InventoryResult { IsIncomplete: true })
                record?.Invoke(source);
            return rows ?? Array.Empty<ApplicationUninstallerEntry>();
        }

        private static List<ApplicationUninstallerEntry> GetMiscUninstallerEntries(
            ListGenerationProgress.ListGenerationCallback progressCallback, IEnumerable<Type> factoryTypes,
            bool parallel, Action<Type> record)
        {
            var otherResults = new List<ApplicationUninstallerEntry>();
            var miscFactories = new List<IIndependantUninstallerFactory>();
            foreach (var type in factoryTypes)
            {
                try
                {
                    var factory = (IIndependantUninstallerFactory)Activator.CreateInstance(type);
                    if (factory.IsEnabled()) miscFactories.Add(factory);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    record?.Invoke(type);
                    PremadeDialogs.GenericError(ex);
                }
            }

            var tasks = parallel && miscFactories.Count > 1
                ? miscFactories.Select(factory => Task.Run(() => ReadFactory(factory, null, record))).ToArray()
                : null;
            if (tasks != null) Task.WhenAll(tasks).GetAwaiter().GetResult();
            for (var i = 0; i < miscFactories.Count; i++)
            {
                var factory = miscFactories[i];
                if (tasks == null)
                {
                    string displayName;
                    try { displayName = factory.DisplayName; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        PremadeDialogs.GenericError(ex);
                        displayName = factory.GetType().Name;
                    }
                    progressCallback(new ListGenerationProgress(i, miscFactories.Count, displayName));
                }
                var rows = tasks == null ? ReadFactory(factory, null, record) : tasks[i].Result;
                try
                {
                    MergeResults(otherResults, rows, null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    record?.Invoke(factory.GetType());
                    PremadeDialogs.GenericError(ex);
                }
            }

            return otherResults;
        }

        /// <summary>
        /// Attach startup entries to uninstaller entries that are automatically detected as related.
        /// </summary>
        public static void AttachStartupEntries(IEnumerable<ApplicationUninstallerEntry> uninstallers, IEnumerable<StartupEntryBase> startupEntries)
        {
            // Using DoForEach to avoid multiple enumerations
            StartupManager.AssignStartupEntries(uninstallers
                .DoForEach(x => { if (x != null) x.StartupEntries = null; }), startupEntries);
        }
    }
}

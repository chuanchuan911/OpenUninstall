/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): thread-safe cache access and atomic temporary-file Save() to prevent InfoCache.xml corruption.
    Modified by OpenUninstall (2026): do not delete a file when reading a corrupt or inaccessible cache.
*/

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using Klocman.Extensions;
using Klocman.Tools;

namespace UninstallTools.Factory
{
    public class ApplicationUninstallerFactoryCache
    {
        private readonly object _sync = new();

        private ApplicationUninstallerFactoryCache(string filename, Dictionary<string, ApplicationUninstallerEntry> cacheData)
        {
            Filename = filename;
            Cache = cacheData;
        }

        public ApplicationUninstallerFactoryCache(string filename) : this(filename, new Dictionary<string, ApplicationUninstallerEntry>())
        {
        }

        public ApplicationUninstallerEntry TryGetCachedItem(ApplicationUninstallerEntry notCachedEntry)
        {
            var id = notCachedEntry?.GetCacheId();
            if (string.IsNullOrEmpty(id))
                return null;

            lock (_sync)
            {
                return Cache.TryGetValue(id, out var matchedEntry) ? matchedEntry : null;
            }
        }

        public void TryCacheItem(ApplicationUninstallerEntry item)
        {
            var id = item?.GetCacheId();
            if (string.IsNullOrEmpty(id))
                return;

            lock (_sync)
            {
                Cache[id] = item;
            }
        }

        private Dictionary<string, ApplicationUninstallerEntry> Cache { get; }

        public string Filename { get; set; }
        public bool SerializeIcons { get; set; }

        private static byte[] SerializeIcon(Icon ic)
        {
            using (var stream = new MemoryStream())
            {
                ic.Save(stream);
                return stream.ToArray();
            }
        }

        private static Icon DeserializeIcon(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes, false))
                return new Icon(stream);
        }

        public void Read()
        {
            lock (_sync)
            {
                try
                {
                    var result = SerializationTools.DeserializeFromXml<List<CacheEntry>>(Filename);

                    Cache.Clear();

                    // Ignore entries if more than 1 have the same cache id
                    foreach (var group in result
                                          .GroupBy(x => x.Entry.GetCacheId())
                                          .Where(g => g.Key != null && g.CountEquals(1)))
                    {
                        var cacheEntry = group.Single();

                        if (SerializeIcons && cacheEntry.Icon != null)
                            cacheEntry.Entry.IconBitmap = DeserializeIcon(cacheEntry.Icon);

                        Cache.Add(group.Key, cacheEntry.Entry);
                    }
                }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.WriteLine($@"Failed to load cache from {Filename} - {e}");
                    Cache.Clear();
                }
            }
        }

        public void Save()
        {
            List<CacheEntry> snapshot;
            lock (_sync)
            {
                snapshot = Cache.Select(x => new CacheEntry(
                    x.Value,
                    SerializeIcons && x.Value.IconBitmap != null ? SerializeIcon(x.Value.IconBitmap) : null))
                    .ToList();
            }

            var tmpFile = Filename + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                SerializationTools.SerializeToXml(tmpFile, snapshot);
                File.Move(tmpFile, Filename, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
            }
        }

        public class CacheEntry
        {
            public CacheEntry()
            {
            }

            public CacheEntry(ApplicationUninstallerEntry entry, byte[] icon)
            {
                Entry = entry;
                Icon = icon;
            }

            public ApplicationUninstallerEntry Entry { get; set; }
            public byte[] Icon { get; set; }
        }

        public void Delete()
        {
            lock (_sync)
            {
                Cache.Clear();
            }

            try
            {
                File.Delete(Filename);
            }
            catch
            {
                System.Threading.Thread.Sleep(50);
                try { File.Delete(Filename); } catch { }
            }
        }
    }
}
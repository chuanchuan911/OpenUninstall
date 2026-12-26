namespace OpenUninstall.Core;

/// <summary>
/// Publish the recovery information before changing the original. A crash can
/// leave a prepared item. Recovery checks the payload and destination again
/// and never infers that an existing destination belongs to this batch.
/// </summary>
internal sealed class RecoveryJournal
{
    private readonly RollbackTrashService.TrashManifest _manifest;
    public string DirectoryPath { get; }
    public string ManifestPath { get; }
    public bool HasItems => _manifest.Items.Count != 0;

    public RecoveryJournal(string name)
    {
        DirectoryPath = RollbackTrashService.CreateBatchDir(name);
        ManifestPath = Path.Combine(DirectoryPath, "manifest.json");
        _manifest = new()
        {
            Format = 3, Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            TargetName = name, TrashDir = DirectoryPath
        };
    }

    private void Persist() => RollbackTrashService.SaveManifest(ManifestPath, _manifest);

    private void Prepare(RollbackTrashService.ManifestEntry item)
    {
        item.EntryHash = Fingerprint.Entry(item);
        item.State = "prepared";
        _manifest.Items.Add(item);
        try { Persist(); }
        catch
        {
            _manifest.Items.Remove(item);
            throw;
        }
    }

    private bool Abandon(RollbackTrashService.ManifestEntry item)
    {
        // A definitively rolled back transaction must never become a later
        // restore operation. Keep a prepared record only if completion is unknown.
        _manifest.Items.Remove(item);
        Persist();
        return false;
    }

    private void Saved(RollbackTrashService.ManifestEntry item)
    {
        item.State = "saved";
        Persist();
    }

    public bool Move(string source, int index, bool expectDirectory, bool allowReal, out bool backupExists, string? expectedObservation = null)
    {
        backupExists = false;
        if (!SafetyGate.IsLiteralAbsolutePath(source)) return false;
        var path = SafetyGate.CanonicalizePath(source);
        if (string.IsNullOrEmpty(path) || !SafetyGate.CheckPath(source, allowReal).Allowed ||
            SafetyGate.IsReparsePoint(path) || !(expectDirectory ? Directory.Exists(path) : File.Exists(path)))
            return false;
        var item = new RollbackTrashService.ManifestEntry
        {
            Kind = expectDirectory ? "dir" : "file", OriginalPath = path,
            SavedPath = RollbackTrashService.PayloadPath(path, DirectoryPath, index)
        };
        if (Path.Exists(item.SavedPath) || !SafetyGate.IsLiteralAbsolutePath(item.SavedPath)) return false;
        try
        {
            item.PayloadHash = Fingerprint.Tree(path, expectDirectory);
            if (expectedObservation != null && expectedObservation != item.PayloadHash)
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        Prepare(item);
        var moved = RollbackTrashService.MoveChecked(path, DirectoryPath, index, out var saved,
            out _, allowReal, expectDirectory, item.PayloadHash);
        backupExists = !string.IsNullOrEmpty(saved) && Path.Exists(saved);
        if (!backupExists) return Abandon(item);
        if (item.PayloadHash != Fingerprint.Tree(saved, expectDirectory))
            throw new IOException("移入回收站后内容校验不一致，请保留批次并人工核对");
        Saved(item);
        return moved;
    }

    public bool RemoveKey(string key, int index, string appName, bool allowReal,
        string? expectedObservation = null, string? existingBackup = null)
    {
        var backup = Path.Combine(DirectoryPath, $"reg-{index}.regbak.json");
        if (!SafetyGate.CheckRegistryKey(key, allowReal).Allowed) return false;
        var discardOwnedCopy = false;
        try
        {
            if (existingBackup != null)
            {
                using var original = File.OpenRead(existingBackup);
                using var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                discardOwnedCopy = true;
                original.CopyTo(copy);
                copy.Flush(flushToDisk: true);
            }
            else
            {
                if (!RegBackupService.BackupKey(key, backup, appName).Ok) return false;
                discardOwnedCopy = true;
            }
            using var pin = File.OpenRead(backup);
            var doc = RegBackupService.ReadBackupFile(backup);
            if (doc == null || (expectedObservation != null && Fingerprint.Json(doc.Keys) != expectedObservation))
                return false;
            var item = new RollbackTrashService.ManifestEntry
            {
                Kind = "regKey", OriginalPath = SafetyGate.NormalizeRegKey(key), SavedPath = backup,
                PayloadHash = Fingerprint.RegistryBackup(doc)
            };
            Prepare(item);
            discardOwnedCopy = false;
            if (!RegBackupService.DeleteBackedUpKey(key, backup, allowReal))
            {
                Abandon(item);
                discardOwnedCopy = true;
                return false;
            }
            Saved(item);
            return true;
        }
        finally
        {
            // Only the exclusively created, unused copy can be discarded here.
            if (discardOwnedCopy) File.Delete(backup);
        }
    }

    public bool RemoveValue(string key, string name, bool allowReal, string? expectedObservation = null)
    {
        if (!SafetyGate.CheckRegistryValue(key, name, allowReal).Allowed ||
            !RegBackupService.TryCaptureSingleValue(key, name, out var exists, out var snapshot) ||
            !exists || snapshot == null || (expectedObservation != null && Fingerprint.Json(snapshot) != expectedObservation))
            return false;
        var item = new RollbackTrashService.ManifestEntry
        {
            Kind = "regValue", OriginalPath = SafetyGate.NormalizeRegKey(key), ValueName = name, SavedRegValue = snapshot,
            PayloadHash = Fingerprint.Json(snapshot)
        };
        Prepare(item);
        if (!RegBackupService.DeleteCapturedValue(key, snapshot, allowReal))
            return Abandon(item);
        Saved(item);
        return true;
    }

    public void Finish()
    {
        if (HasItems)
        {
            _manifest.Complete = true;
            Persist();
        }
        else
        {
            // Do not recursively remove a directory merely because no item succeeded.
            if (File.Exists(ManifestPath) && RollbackTrashService.ReadManifest(ManifestPath)?.Items.Count == 0)
                File.Delete(ManifestPath);
            if (!Directory.EnumerateFileSystemEntries(DirectoryPath).Any())
                Directory.Delete(DirectoryPath, recursive: false);
        }
    }
}

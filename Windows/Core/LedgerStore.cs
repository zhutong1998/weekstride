using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeekStride;

public sealed partial class LedgerStore
{
    private static readonly DateTimeOffset CocoaEpoch = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JSONOptions = new() { WriteIndented = true };
    private readonly object gate = new();
    private readonly string dataFile;
    private readonly string attachmentsDirectory;
    private JsonObject data;

    public string DirectoryPath { get; }

    public LedgerStore(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        Directory.CreateDirectory(DirectoryPath);
        CheckDirectory(DirectoryPath);
        dataFile = Path.Combine(DirectoryPath, "data.json");
        attachmentsDirectory = Path.Combine(DirectoryPath, "attachments");
        Directory.CreateDirectory(attachmentsDirectory);
        CheckDirectory(attachmentsDirectory);
        using var lease = AcquireLease();
        data = ReadCurrent();
    }

    public static string NewId() => Guid.NewGuid().ToString("D").ToUpperInvariant();

    public static double EncodeDate(DateTimeOffset date) => (date - CocoaEpoch).TotalSeconds;

    public static DateTimeOffset DecodeDate(double date)
    {
        if (!double.IsFinite(date) || date < -63_113_904_000 || date >= 252_423_993_600)
            throw Invalid("A ledger date is outside the supported range.");
        return CocoaEpoch.AddSeconds(date);
    }

    public JsonObject Read()
    {
        lock (gate)
            return (JsonObject)data.DeepClone();
    }

    public void Update(Action<JsonObject> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (gate)
        {
            using var lease = AcquireLease();
            data = ReadCurrent();
            var next = (JsonObject)data.DeepClone();
            mutation(next);
            Commit(next);
        }
    }

    public string AttachmentPath(string storedName)
    {
        CheckDirectory(attachmentsDirectory);
        var path = Path.Combine(attachmentsDirectory, CheckAttachmentName(storedName));
        if (Attributes(path) is not null)
            CheckFile(path);
        return path;
    }

    public void AddAttachments(string taskId, IEnumerable<string> paths, JsonObject? taskToCreate = null)
    {
        lock (gate)
        {
            using var lease = AcquireLease();
            data = ReadCurrent();
            var next = (JsonObject)data.DeepClone();
            var task = taskToCreate is null ? TaskById(next, taskId) : (JsonObject)taskToCreate.DeepClone();
            if (taskToCreate is not null)
            {
                var id = RequireId(JsonValue.Create(taskId));
                var tasks = RequireArray(next, "tasks");
                if (RequireId(task["id"]) != id || Objects(tasks).Any(item => RequireId(item["id"]) == id))
                    throw Invalid("The draft no longer matches this task.");
                tasks.Add(task);
                Validate(next);
            }
            var children = RequireArray(task, "attachments");
            var added = new List<string>();
            try
            {
                foreach (var path in paths)
                {
                    var source = Path.GetFullPath(path);
                    var suffix = new string(Path.GetExtension(source).Where(char.IsAsciiLetterOrDigit).Take(20).ToArray());
                    var storedName = NewId() + (suffix.Length == 0 ? "" : "." + suffix);
                    var target = AttachmentPath(storedName);
                    CopyFile(source, target);
                    added.Add(target);
                    children.Add(new JsonObject
                    {
                        ["id"] = NewId(),
                        ["name"] = Path.GetFileName(source),
                        ["storedName"] = storedName,
                        ["size"] = new FileInfo(target).Length,
                    });
                }
                if (added.Count > 0)
                    task["updatedAt"] = EncodeDate(DateTimeOffset.Now);
                Commit(next);
            }
            catch
            {
                foreach (var target in added)
                    TryDeleteFile(target);
                throw;
            }
        }
    }

    public void ExportBackup(string folder)
    {
        lock (gate)
        {
            using var lease = AcquireLease();
            data = ReadCurrent();
            WriteBackup(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), data, requireComplete: true);
        }
    }

    public void RestoreBackup(string folder)
    {
        lock (gate)
        {
            using var lease = AcquireLease();
            data = ReadCurrent();
            folder = Path.GetFullPath(folder);
            CheckDirectory(folder);
            var sourceDirectory = Path.Combine(folder, "attachments");
            CheckDirectory(sourceDirectory);
            var next = ReadLedger(Path.Combine(folder, "data.json"));
            // Once upgraded, older clients must stay locked out, even after importing a v1 backup.
            var version = RequireInteger(data["schemaVersion"], "schema version");
            if (version > RequireInteger(next["schemaVersion"], "schema version"))
                next["schemaVersion"] = (int)version;
            var incoming = Attachments(next);
            var existing = Attachments(data);
            var replacements = new List<(AttachmentRecord Attachment, bool Repair)>();
            foreach (var attachment in incoming.Values)
            {
                var source = Path.Combine(sourceDirectory, attachment.StoredName);
                var target = AttachmentPath(attachment.StoredName);
                CheckFile(source, attachment.Size);
                if (Attributes(target) is null)
                {
                    replacements.Add((attachment, false));
                    continue;
                }
                CheckFile(target);
                var size = new FileInfo(target).Length;
                if (size == attachment.Size && SameBytes(source, target))
                    continue;
                if (!existing.TryGetValue(attachment.StoredName, out var original) || size == original.Size)
                    throw Invalid("A backup attachment conflicts with a file already stored in WeekStride.");
                replacements.Add((attachment, true));
            }
            if (replacements.Count == 0 && JsonNode.DeepEquals(data, next))
                return;

            var safetyDirectory = Path.Combine(DirectoryPath, "Backups");
            Directory.CreateDirectory(safetyDirectory);
            CheckDirectory(safetyDirectory);
            var safetyName = $"before-import-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{NewId()}";
            string safety;
            try
            {
                safety = Path.Combine(safetyDirectory, safetyName + ".workledgerbackup");
                WriteBackup(safety, data, requireComplete: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                safety = Path.Combine(safetyDirectory, safetyName + ".workledgerrescue");
                WriteBackup(safety, data, requireComplete: false);
            }

            var added = new List<string>();
            var displaced = new List<(string Path, string Original)>();
            try
            {
                foreach (var (attachment, repair) in replacements)
                {
                    var target = AttachmentPath(attachment.StoredName);
                    if (repair)
                    {
                        var originals = Path.Combine(safety, "replaced-originals");
                        Directory.CreateDirectory(originals);
                        CheckDirectory(originals);
                        var original = Path.Combine(originals, attachment.StoredName);
                        File.Move(target, original);
                        displaced.Add((target, original));
                    }
                    CopyFile(Path.Combine(sourceDirectory, attachment.StoredName), target, attachment.Size);
                    added.Add(target);
                }
                Commit(next);
            }
            catch (Exception error)
            {
                foreach (var target in added)
                    TryDeleteFile(target);
                var rollbackErrors = new List<Exception> { error };
                foreach (var (target, original) in displaced.AsEnumerable().Reverse())
                {
                    try { File.Move(original, target); }
                    catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                    {
                        rollbackErrors.Add(rollbackError);
                    }
                }
                if (rollbackErrors.Count > 1)
                    throw new IOException($"The restore was interrupted. Original attachments are still saved in {safety}.",
                        new AggregateException(rollbackErrors));
                throw;
            }
        }
    }

    private void WriteBackup(string destination, JsonObject snapshot, bool requireComplete)
    {
        if (Attributes(destination) is not null)
            throw new IOException("Choose a new backup folder name.");
        var parent = Path.GetDirectoryName(destination) ?? throw Invalid("Choose a backup folder.");
        CheckDirectory(parent);
        // Stage on the destination volume so publishing the backup is a single rename.
        var staging = Path.Combine(parent, ".weekstride-backup-" + NewId());
        try
        {
            var targetDirectory = Path.Combine(staging, "attachments");
            Directory.CreateDirectory(targetDirectory);
            var issues = new JsonArray();
            foreach (var attachment in Attachments(snapshot).Values)
            {
                try
                {
                    var source = AttachmentPath(attachment.StoredName);
                    CopyFile(source, Path.Combine(targetDirectory, attachment.StoredName), requireComplete ? attachment.Size : null);
                    if (!requireComplete && new FileInfo(source).Length != attachment.Size)
                        issues.Add("Attachment size mismatch: " + attachment.StoredName);
                }
                catch (Exception error) when (!requireComplete && (error is IOException or UnauthorizedAccessException))
                {
                    issues.Add("Attachment unavailable: " + attachment.StoredName);
                }
            }
            WriteJson(Path.Combine(staging, requireComplete ? "data.json" : "snapshot.json"), snapshot);
            if (!requireComplete)
                WriteJson(Path.Combine(staging, "manifest.json"), new JsonObject
                {
                    ["format"] = "weekstride-rescue-v1",
                    ["completeBackup"] = false,
                    ["issues"] = issues,
                });
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private FileStream AcquireLease()
    {
        var lockPath = Path.Combine(DirectoryPath, ".ledger.lock");
        if (Attributes(lockPath) is not null)
            CheckFile(lockPath);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(20);
            }
        }
    }

    private JsonObject ReadCurrent()
    {
        if (Attributes(dataFile) is not null)
            return ReadLedger(dataFile);
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["projects"] = new JsonArray(),
            ["tags"] = new JsonArray(),
            ["tasks"] = new JsonArray(),
        };
    }

    private static JsonObject ReadLedger(string path)
    {
        CheckFile(path);
        using var stream = File.OpenRead(path);
        var snapshot = JsonNode.Parse(stream) as JsonObject ?? throw Invalid("The ledger file must contain a JSON object.");
        Validate(snapshot);
        return snapshot;
    }

    private void Commit(JsonObject next)
    {
        if (JsonNode.DeepEquals(data, next))
            return;
        next = (JsonObject)next.DeepClone();
        Validate(next);
        if (Attributes(dataFile) is not null)
            CheckFile(dataFile);
        var temporary = Path.Combine(DirectoryPath, ".ledger-" + NewId());
        try
        {
            WriteJson(temporary, next);
            File.Move(temporary, dataFile, overwrite: true);
            data = next;
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static void WriteJson(string path, JsonObject value)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, value, JSONOptions);
        file.Flush(flushToDisk: true);
    }

    private static void CopyFile(string source, string destination, long? size = null)
    {
        CheckFile(source, size);
        var created = false;
        try
        {
            using var input = File.OpenRead(source);
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            input.CopyTo(output);
            if (size is { } expected && output.Length != expected)
                throw Invalid("A file changed while it was being copied.");
            output.Flush(flushToDisk: true);
        }
        catch
        {
            if (created)
                TryDeleteFile(destination);
            throw;
        }
    }

    private static bool SameBytes(string left, string right)
    {
        using var a = File.OpenRead(left);
        using var b = File.OpenRead(right);
        return SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CheckFile(string path, long? size = null)
    {
        var attributes = Attributes(path);
        if (attributes is null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            size.HasValue && new FileInfo(path).Length != size.Value)
            throw Invalid("An expected regular file is missing, linked, or damaged.");
    }

    private static void CheckDirectory(string path)
    {
        var attributes = Attributes(path);
        if (attributes is null || (attributes.Value & FileAttributes.Directory) == 0 || (attributes.Value & FileAttributes.ReparsePoint) != 0)
            throw Invalid("An expected directory is missing or linked.");
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

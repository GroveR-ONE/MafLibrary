using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

static class BackupRestore
{
    public static async Task<IResult> HandleAsync(HttpRequest request, LibraryStore store, string dataRoot, string uploadsRoot, SemaphoreSlim gate, JsonSerializerOptions jsonOptions)
    {
        if (!request.HttpContext.Items.ContainsKey("maf-user")) return Results.Unauthorized();
        if (!request.HasFormContentType || request.Headers["X-Maf-Restore"] != "1")
            return Results.BadRequest("Ожидается загрузка ZIP из инструментов библиотеки.");
        IFormCollection form;
        try { form = await request.ReadFormAsync(request.HttpContext.RequestAborted); }
        catch (InvalidDataException) { return Results.BadRequest("Не удалось прочитать загрузку ZIP."); }
        var file = form.Files.GetFile("file");
        var mode = form["mode"].ToString();
        if (file is null || file.Length == 0) return Results.BadRequest("Выберите ZIP-архив.");
        if (file.Length > 100L * 1024 * 1024) return Results.BadRequest("ZIP не должен превышать 100 МБ.");
        if (mode is not ("merge" or "replace")) return Results.BadRequest("Выберите режим объединения или полной замены.");

        var work = Path.Combine(dataRoot, $".restore-{Guid.NewGuid():N}");
        var staged = Path.Combine(work, "data");
        var preserveWork = false;
        await gate.WaitAsync(request.HttpContext.RequestAborted);
        try
        {
            Directory.CreateDirectory(staged);
            var zipPath = Path.Combine(work, "upload.zip");
            await using (var input = file.OpenReadStream())
            await using (var output = File.Create(zipPath))
                await input.CopyToAsync(output, request.HttpContext.RequestAborted);

            ExtractArchive(zipPath, staged, request.HttpContext.RequestAborted);
            var dbPath = Path.Combine(staged, "library.db");
            var jsonPath = Path.Combine(staged, "library.json");
            if (!File.Exists(dbPath) || !File.Exists(jsonPath)) return Results.BadRequest("В архиве отсутствует library.db или library.json.");

            await using var jsonStream = File.OpenRead(jsonPath);
            var json = await JsonSerializer.DeserializeAsync<LibraryData>(jsonStream, jsonOptions, request.HttpContext.RequestAborted);
            if (json?.Items is null || json.Items.Any(item => item is null)) return Results.BadRequest("library.json не распознан.");
            var imported = ReadAndValidateDatabase(dbPath, staged, json);
            request.HttpContext.RequestAborted.ThrowIfCancellationRequested();
            var rollback = mode == "replace" ? CreateRollback(store, dataRoot, uploadsRoot) : null;

            if (mode == "replace")
            {
                var stagedUploads = Path.Combine(staged, "uploads");
                var oldUploads = Path.Combine(work, "previous-uploads");
                Directory.CreateDirectory(Path.Combine(stagedUploads, ".staging"));
                // Keep the original directory intact until the SQLite transaction commits.
                Directory.Move(uploadsRoot, oldUploads);
                var moved = false;
                try
                {
                    Directory.Move(stagedUploads, uploadsRoot);
                    moved = true;
                    store.ImportAll(imported);
                }
                catch
                {
                    // Retain the original directory as well as the backup if moving it back fails.
                    preserveWork = true;
                    if (moved) Directory.Move(uploadsRoot, stagedUploads);
                    Directory.Move(oldUploads, uploadsRoot);
                    preserveWork = false;
                    throw;
                }
                return Results.Ok(new { mode, added = imported.Items.Count, skipped = 0, rollback = Path.GetFileName(rollback) });
            }

            var existing = store.GetItemIds();
            var newItems = imported.Items.Where(item => !existing.Contains(item.Id)).ToList();
            var copied = new List<string>();
            try
            {
                var reserved = store.Load().Items.SelectMany(item => item.Assets).Select(asset => asset.StoredName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var asset in newItems.SelectMany(item => item.Assets))
                {
                    var source = Path.Combine(staged, "uploads", asset.StoredName);
                    var stored = asset.StoredName;
                    while (!reserved.Add(stored) || File.Exists(Path.Combine(uploadsRoot, stored)))
                        stored = Guid.NewGuid().ToString("N") + Path.GetExtension(asset.StoredName);
                    var target = Path.Combine(uploadsRoot, stored);
                    using var output = new FileStream(target, FileMode.CreateNew);
                    copied.Add(target);
                    using var input = File.OpenRead(source);
                    input.CopyTo(output);
                    asset.StoredName = stored;
                }
                var merged = store.MergeImport(new LibraryData { Categories = imported.Categories, Orders = imported.Orders, Items = newItems }, uploadsRoot, true);
                return Results.Ok(new { mode, added = merged.Added, skipped = imported.Items.Count - merged.Added });
            }
            catch
            {
                foreach (var path in copied) TryDelete(() => File.Delete(path));
                throw;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        { return Results.BadRequest("Архив повреждён или имеет неподдерживаемый формат."); }
        catch (OperationCanceledException) { return Results.StatusCode(499); }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            request.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(BackupRestore)).LogError(ex, "Restore failed");
            return Results.Problem("Восстановление не выполнено. Подробности записаны в журнал сервера.", statusCode: 500);
        }
        finally
        {
            if (!preserveWork) TryDelete(() => Directory.Delete(work, true));
            gate.Release();
        }
    }

    private static LibraryData ReadAndValidateDatabase(string path, string staged, LibraryData json)
    {
        LibraryData data;
        try
        {
            ValidateDatabase(path);
            data = LibraryStore.Read(path);
        }
        catch (SqliteException ex) { throw new InvalidDataException("Некорректная или неподдерживаемая база SQLite.", ex); }
        var jsonIds = json.Items.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (data.Items.Count != json.Items.Count || data.Items.Count != jsonIds.Count || data.Items.Any(item => !jsonIds.Remove(item.Id) || string.IsNullOrWhiteSpace(item.OrderNumber) || string.IsNullOrWhiteSpace(item.ProductNumber) || !SafeId(item.Id)))
            throw new InvalidDataException("Некорректные изделия в архиве или снимки не совпадают.");
        var assetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in data.Items.SelectMany(item => item.Assets))
        {
            var name = Path.GetFileName(asset.StoredName);
            if (name != asset.StoredName || !SafePart(name) || !SafeId(asset.Id) || !assetNames.Add(name)) throw new InvalidDataException("Некорректное имя ассета.");
            var pathOnDisk = Path.Combine(staged, "uploads", name);
            if (!File.Exists(pathOnDisk) || new FileInfo(pathOnDisk).Length != asset.Size) throw new InvalidDataException($"Ассет {name} отсутствует или повреждён.");
        }
        return data;
    }

    private static void ValidateDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA trusted_schema = OFF;";
        check.ExecuteNonQuery();
        check.CommandText = "PRAGMA integrity_check;";
        if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Проверка целостности SQLite не пройдена.");
        check.CommandText = "PRAGMA foreign_key_check;";
        using var reader = check.ExecuteReader();
        if (reader.Read()) throw new InvalidDataException("Проверка связей SQLite не пройдена.");
    }

    private static string CreateRollback(LibraryStore store, string dataRoot, string uploadsRoot)
    {
        var rollback = Path.Combine(dataRoot, $"pre-restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rollback);
        try
        {
            store.BackupTo(Path.Combine(rollback, "library.db"));
            ValidateDatabase(Path.Combine(rollback, "library.db"));
            CopyDirectory(uploadsRoot, Path.Combine(rollback, "uploads"));
            foreach (var name in new[] { "library.json", "library.json.old" })
                if (File.Exists(Path.Combine(dataRoot, name))) File.Copy(Path.Combine(dataRoot, name), Path.Combine(rollback, name));
        }
        catch { TryDelete(() => Directory.Delete(rollback, true)); throw; }
        return rollback;
    }
    private static void ExtractArchive(string zipPath, string destination, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        const long maxExpanded = 1024L * 1024 * 1024;
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[64 * 1024];
        if (archive.Entries.Count > 25_000) throw new InvalidDataException("Слишком много файлов в архиве.");
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var parts = name.TrimEnd('/').Split('/');
            var isUpload = parts[0] == "uploads" && !parts.Skip(1).Any(part => part.Equals(".staging", StringComparison.OrdinalIgnoreCase));
            if (!parts.All(SafePart) || (!isUpload && name is not ("library.db" or "library.json" or "library.json.old")))
                throw new InvalidDataException("Небезопасный путь в архиве.");
            if (name.EndsWith('/')) continue;
            if (name == "uploads" || !seen.Add(name) || entry.Length > maxExpanded - total || (name == "library.json" && entry.Length > 32L * 1024 * 1024))
                throw new InvalidDataException("Дубликат или превышен размер архива.");
            var target = Path.Combine(destination, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew);
            long written = 0;
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                written += read;
                if (written > entry.Length) throw new InvalidDataException("Размер файла в ZIP не совпадает.");
                output.Write(buffer, 0, read);
            }
            if (written != entry.Length) throw new InvalidDataException("Размер файла в ZIP не совпадает.");
            total += written;
        }
    }
    private static bool SafeId(string id) => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool SafePart(string name) => name.Length > 0 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) &&
        !System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static void CopyDirectory(string source, string target)
    { Directory.CreateDirectory(target); if (!Directory.Exists(source)) return; foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)) { var rel = Path.GetRelativePath(source, file); var dest = Path.Combine(target, rel); Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Copy(file, dest, true); } }
    private static void TryDelete(Action action) { try { action(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
}

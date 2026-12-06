using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

[assembly: AssemblyTitle("Agy Usage Patcher")]
[assembly: AssemblyDescription("Local Antigravity CLI usage compatibility patch")]
[assembly: AssemblyVersion("1.0.0.0")]

internal static class Program
{
    private const string GateFunction = "google3/third_party/jetski/cli/backend/backend.(*ServerBackend).handleAuthResult.func1";
    private const string ErrorFunction = "google3/third_party/jetski/cli/backend/backend.IneligibilityFromResult";
    private static readonly byte[] Stock = { 0x80, 0x79, 0x08, 0x00 };
    private static readonly byte[] Patched = { 0x48, 0x85, 0xc9, 0x90 };
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static bool machineOutput;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        bool interactive = !args.Any(a => a.StartsWith("--", StringComparison.Ordinal));
        int exitCode;
        try
        {
            exitCode = Run(args, interactive);
        }
        catch (Exception error)
        {
            if (machineOutput) Console.WriteLine(Json.Serialize(new { status = "error", error = error.Message }));
            else Console.WriteLine("Ошибка: " + error.Message);
            exitCode = 1;
        }
        if (interactive && !Console.IsInputRedirected)
        {
            Console.WriteLine("\nНажмите Enter, чтобы закрыть окно.");
            Console.ReadLine();
        }
        return exitCode;
    }

    private static int Run(string[] args, bool interactive)
    {
        string action = "check";
        string backupRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgyUsagePatcher", "backups");
        string t3Home = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (String.IsNullOrWhiteSpace(t3Home)) t3Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        var explicitPaths = new List<string>();
        string selectedAction = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--help")
            {
                Console.WriteLine("Agy Usage Patcher 1.0.0\n\nДвойной щелчок — меню. Без сети, входа в аккаунт и прав администратора.\n\n--check          Проверить, ничего не менять\n--apply          Применить с резервной копией\n--restore        Отменить только это исправление\n--path FILE      Выбрать agy.exe (можно несколько)\n--t3-home DIR    Корневая папка Т3код, по умолчанию %USERPROFILE%\\.t3\n--backup-dir DIR Папка резервных копий\n--json           Результат в JSON\n\nКоды: 0 — успех; 1 — ошибка; 2 — требуется исправление; 3 — неизвестная сборка.\nПосле применения обновите статус провайдера в Т3код.");
                return 0;
            }
            if (arg == "--json") machineOutput = true;
            else if (arg == "--apply" || arg == "--check" || arg == "--restore")
            {
                if (selectedAction != null && selectedAction != arg) throw new ArgumentException("Выберите одно действие.");
                selectedAction = arg;
                action = arg.Substring(2);
            }
            else if (arg == "--path" || arg == "--backup-dir" || arg == "--t3-home")
            {
                if (++i >= args.Length || args[i].StartsWith("--")) throw new ArgumentException("После " + arg + " нужен путь.");
                if (arg == "--path") explicitPaths.Add(args[i]);
                else if (arg == "--backup-dir") backupRoot = args[i];
                else t3Home = args[i];
            }
            else if (arg.StartsWith("--")) throw new ArgumentException("Неизвестный параметр: " + arg);
            else explicitPaths.Add(arg);
        }
        backupRoot = Path.GetFullPath(backupRoot);
        var discoveryErrors = new List<Result>();
        var targets = explicitPaths.Count > 0 ? explicitPaths : Discover(t3Home, discoveryErrors);
        targets = targets.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (interactive)
        {
            Console.WriteLine("Agy Usage Patcher 1.0.0\n\nИсправляет чтение лимитов Antigravity в Т3код и команде agy usage.\nМеняет только известную локальную проверку. Серверные лимиты остаются прежними.\nНе завершает процессы и не читает данные входа.\n");
            foreach (string target in targets) Console.WriteLine("Найден: " + target);
            Console.WriteLine("\n1 — применить (Enter)\n2 — проверить\n3 — откатить\n0 — выйти");
            string answer = Console.ReadLine();
            if (answer == "0" || answer == null) return 0;
            if (answer == "" || answer == "1") action = "apply";
            else if (answer == "2") action = "check";
            else if (answer == "3") action = "restore";
            else throw new ArgumentException("Неизвестный пункт меню.");
        }
        var results = new List<Result>(discoveryErrors);
        foreach (string target in targets)
        {
            try { results.Add(Process(target, action, backupRoot)); }
            catch (Exception error)
            {
                string message = error is IOException || error is UnauthorizedAccessException
                    ? "Не удалось открыть или изменить файл. Если он занят, завершите сеансы Antigravity в Т3код и повторите. Подробность: " + error.Message
                    : error.Message;
                results.Add(new Result { path = target, status = "error", message = message });
            }
        }
        if (results.Count == 0) results.Add(new Result { status = "error", message = "agy.exe не найден. Укажите его через --path." });
        int code = results.Any(r => r.status == "error") ? 1
            : results.Any(r => r.status == "unsupported") ? 3
            : action == "check" && results.Any(r => r.status == "stock") ? 2 : 0;
        if (machineOutput) Console.WriteLine(Json.Serialize(new { version = "1.0.0", action = action, exitCode = code, targets = results }));
        else
        {
            foreach (Result result in results)
            {
                Console.WriteLine("\n" + result.path + "\n" + result.message);
                if (result.backup != null) Console.WriteLine("Резервная копия: " + result.backup);
            }
            if (action == "apply" && results.Any(r => r.status == "patched" || r.status == "already-patched"))
                Console.WriteLine("\nВ Т3код обновите статус провайдера Antigravity.\nПосле обновления agy запустите патчер снова. Неизвестные участки кода он не меняет.");
        }
        return code;
    }

    private static List<string> Discover(string t3Home, List<Result> errors)
    {
        var paths = new List<string>();
        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        paths.Add(Path.Combine(local, "agy", "bin", "agy.exe"));
        paths.Add(Path.Combine(userHome, ".gemini", "bin", "agy.exe"));
        paths.Add(Path.Combine(userHome, ".local", "bin", "agy.exe"));
        string managed = Path.Combine(Path.GetFullPath(t3Home), "tools", "antigravity-acp", "win32-x64");
        string active = Path.Combine(managed, "active.json");
        if (File.Exists(active))
        {
            try
            {
                if (new FileInfo(active).Length > 16384) throw new InvalidDataException("Слишком большой файл active.json.");
                var record = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(active));
                object value;
                if (!record.TryGetValue("releaseId", out value) || !(value is string) || !Regex.IsMatch((string)value, "\\A[a-f0-9]{64}\\z"))
                    throw new InvalidDataException("Не удалось определить активную версию Т3код.");
                string binary = Path.Combine(managed, "versions", (string)value, "agy.exe");
                if (!File.Exists(binary)) throw new FileNotFoundException("Активная копия agy в Т3код не найдена.");
                paths.Add(binary);
            }
            catch (Exception error) { errors.Add(new Result { path = active, status = "error", message = error.Message }); }
        }
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                if (!String.IsNullOrWhiteSpace(directory)) paths.Add(Path.Combine(directory.Trim('"'), "agy.exe"));
            }
            catch (ArgumentException) { }
        }
        return paths.Where(File.Exists).ToList();
    }

    private static Result Process(string path, string action, string backupRoot)
    {
        // Checks never create directories or backups and never execute the target.
        if (action == "check")
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Inspection inspection = Inspect(ReadBinary(stream));
                return Describe(path, inspection, inspection.patched ? "already-patched" : "stock");
            }
        }
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            byte[] binary = ReadBinary(stream);
            Inspection inspection = Inspect(binary);
            if (inspection.offset < 0) return Describe(path, inspection, "unsupported");
            string manifestPath = Path.Combine(backupRoot, PathKey(path), "latest.json");
            if (action == "restore") return Restore(path, stream, binary, inspection, manifestPath);
            if (inspection.patched) return Describe(path, inspection, "already-patched");
            string before = Hash(binary);
            byte[] original = Slice(binary, inspection.offset, 4);
            Buffer.BlockCopy(Patched, 0, binary, inspection.offset, 4);
            string after = Hash(binary);
            Buffer.BlockCopy(original, 0, binary, inspection.offset, 4);
            string directory = Path.GetDirectoryName(manifestPath);
            Directory.CreateDirectory(directory);
            string backup = Path.Combine(directory, before + ".original.bak");
            if (!File.Exists(backup))
            {
                using (var saved = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    saved.Write(binary, 0, binary.Length);
                    saved.Flush(true);
                }
            }
            if (HashFile(backup) != before) throw new InvalidDataException("Резервная копия не прошла проверку. Файл не изменён.");
            var record = new BackupRecord { target = path, backup = backup, before = before, after = after, offset = inspection.offset, createdAt = DateTime.UtcNow.ToString("o") };
            SaveRecord(manifestPath, record);
            WriteVerified(stream, inspection.offset, original, Patched, after, before);
            return new Result { path = path, status = "patched", offset = inspection.offset, backup = backup, message = "Исправление применено. Резервная копия проверена." };
        }
    }

    private static Result Restore(string path, FileStream stream, byte[] binary, Inspection inspection, string manifestPath)
    {
        if (!inspection.patched) return new Result { path = path, status = "stock", message = "Исправление уже отсутствует. Изменений нет." };
        if (!File.Exists(manifestPath)) throw new InvalidDataException("Нет резервной копии этого патчера. Файл не изменён.");
        if (new FileInfo(manifestPath).Length > 16384) throw new InvalidDataException("Некорректная запись резервной копии.");
        BackupRecord record = Json.Deserialize<BackupRecord>(File.ReadAllText(manifestPath));
        if (record == null || !String.Equals(Path.GetFullPath(record.target), path, StringComparison.OrdinalIgnoreCase)
            || record.offset != inspection.offset || Hash(binary) != record.after)
            throw new InvalidDataException("Файл изменился после исправления. Откат отменён, чтобы сохранить другую версию.");
        if (!File.Exists(record.backup) || HashFile(record.backup) != record.before)
            throw new InvalidDataException("Резервная копия отсутствует или повреждена. Откат отменён.");
        Buffer.BlockCopy(Stock, 0, binary, inspection.offset, 4);
        if (Hash(binary) != record.before) throw new InvalidDataException("Резервная копия отличается не только этим исправлением. Откат отменён.");
        WriteVerified(stream, inspection.offset, Patched, Stock, record.before, record.after);
        return new Result { path = path, status = "restored", offset = inspection.offset, backup = record.backup, message = "Исправление отменено. Остальные байты сохранены." };
    }

    private static void WriteVerified(FileStream stream, int offset, byte[] oldBytes, byte[] newBytes, string expectedHash, string rollbackHash)
    {
        bool changed = false;
        try
        {
            stream.Position = offset;
            byte[] actual = new byte[4];
            if (stream.Read(actual, 0, 4) != 4 || !actual.SequenceEqual(oldBytes)) throw new IOException("Файл изменился перед записью.");
            stream.Position = offset;
            changed = true;
            stream.Write(newBytes, 0, newBytes.Length);
            stream.Flush(true);
            stream.Position = 0;
            if (Hash(stream) != expectedHash) throw new IOException("Проверка записанного файла не прошла.");
        }
        catch
        {
            if (changed)
            {
                stream.Position = offset;
                stream.Write(oldBytes, 0, oldBytes.Length);
                stream.Flush(true);
                stream.Position = 0;
                if (Hash(stream) != rollbackHash) throw new IOException("Не удалось проверить возврат исходного файла. Используйте сохранённую резервную копию.");
            }
            throw;
        }
    }

    private static Result Describe(string path, Inspection inspection, string status)
    {
        if (inspection.offset < 0) return new Result { path = path, status = "unsupported", message = "Сборка не распознана: " + inspection.reason + " Файл не изменён." };
        return new Result { path = path, status = status, offset = inspection.offset,
            message = inspection.patched ? "Исправление уже установлено. Изменений нет." : "Найдена совместимая локальная проверка. Требуется исправление." };
    }

    private static Inspection Inspect(byte[] data)
    {
        try { return InspectPE(data); }
        catch (Exception error)
        {
            if (error is InvalidDataException || error is OverflowException || error is ArgumentException || error is IndexOutOfRangeException)
                return new Inspection { offset = -1, reason = "неизвестный или повреждённый формат" };
            throw;
        }
    }

    private static Inspection InspectPE(byte[] data)
    {
        if (!At(data, 0, new byte[] { 0x4d, 0x5a })) return Unsupported("нужен Windows x64 agy.exe");
        int pe = Checked(U32(data, 0x3c));
        if (!At(data, pe, new byte[] { 0x50, 0x45, 0, 0 }) || U16(data, pe + 4) != 0x8664 || U16(data, pe + 24) != 0x20b)
            return Unsupported("поддерживается только Windows x64");
        int sections = U16(data, pe + 6);
        int sectionStart = pe + 24 + U16(data, pe + 20);
        if (sections < 1 || sections > 64) return Unsupported("неверная таблица PE");
        var text = new Section();
        var rdata = new Section();
        for (int index = 0; index < sections; index++)
        {
            int position = sectionStart + index * 40;
            string name = Encoding.ASCII.GetString(data, position, 8).TrimEnd('\0');
            var section = new Section { address = U32(data, position + 12), size = Checked(U32(data, position + 16)), offset = Checked(U32(data, position + 20)) };
            if (section.offset < 0 || section.size < 0 || (long)section.offset + section.size > data.Length) throw new InvalidDataException();
            if (name == ".text") text = section;
            if (name == ".rdata") rdata = section;
        }
        if (text.size == 0 || rdata.size == 0) return Unsupported("не найдены секции кода Go");
        byte[] magic = { 0xf1, 0xff, 0xff, 0xff, 0, 0, 1, 8 };
        var tables = new List<int>();
        for (int position = rdata.offset; position <= rdata.offset + rdata.size - 72; position++)
            if (data[position] == 0xf1 && At(data, position, magic)) tables.Add(position);
        if (tables.Count != 1) return Unsupported("таблица функций Go неоднозначна");
        int header = tables[0];
        int count = Checked(U64(data, header + 8));
        if (count < 1 || count > 1000000) return Unsupported("неверное число функций Go");
        ulong textStart = U64(data, header + 24);
        ulong imageBase = U64(data, pe + 24 + 24);
        if (textStart != 0 && textStart != imageBase + text.address) return Unsupported("неизвестное размещение кода Go");
        int names = checked(header + Checked(U64(data, header + 32)));
        int table = checked(header + Checked(U64(data, header + 64)));
        if (names < header || table < header || (long)table + (count + 1L) * 8 > (long)rdata.offset + rdata.size) throw new InvalidDataException();
        int gateEntry = -1, gateEnd = -1, errorEntry = -1, gateCount = 0, errorCount = 0;
        for (int index = 0; index < count; index++)
        {
            int entry = Checked(U32(data, table + index * 8));
            int record = checked(table + Checked(U32(data, table + index * 8 + 4)));
            if (record < table || (long)record + 8 > (long)rdata.offset + rdata.size) throw new InvalidDataException();
            int namePosition = checked(names + Checked(U32(data, record + 4)));
            if (namePosition < names || namePosition >= table) throw new InvalidDataException();
            bool isGate = GoNameEquals(data, namePosition, GateFunction, table);
            bool isError = GoNameEquals(data, namePosition, ErrorFunction, table);
            if (isGate)
            {
                gateCount++;
                gateEntry = entry;
                gateEnd = Checked(U32(data, table + (index + 1) * 8));
            }
            if (isError) { errorCount++; errorEntry = entry; }
        }
        if (gateCount != 1 || errorCount != 1 || gateEnd <= gateEntry || gateEnd > text.size || errorEntry < 0 || errorEntry >= text.size)
            return Unsupported("нужные функции не найдены однозначно");
        var candidates = new List<Inspection>();
        byte[] prefix = { 0x48, 0x85, 0xc9, 0x0f, 0x84 };
        byte[] suffix = { 0x48, 0x89, 0xc8, 0x90, 0xe8 };
        byte[] spills = { 0x48, 0x89, 0x84, 0x24, 0xe0, 0, 0, 0, 0x48, 0x89, 0x9c, 0x24, 0xe8, 0, 0, 0, 0x48, 0x89, 0x8c, 0x24, 0xf0, 0, 0, 0 };
        for (int code = gateEntry; code <= gateEnd - 52; code++)
        {
            int offset = text.offset + code;
            if (!At(data, offset, prefix) || !At(data, offset + 13, new byte[] { 0x0f, 0x85 }) || !At(data, offset + 19, suffix) || !At(data, offset + 28, spills)) continue;
            bool patched = At(data, offset + 9, Patched);
            if (!patched && !At(data, offset + 9, Stock)) continue;
            long firstTarget = (long)code + 9 + I32(data, offset + 5);
            long secondTarget = (long)code + 19 + I32(data, offset + 15);
            long callTarget = (long)code + 28 + I32(data, offset + 24);
            if (firstTarget != secondTarget || firstTarget < code + 52 || firstTarget >= gateEnd || callTarget != errorEntry) continue;
            candidates.Add(new Inspection { offset = offset + 9, patched = patched });
        }
        return candidates.Count == 1 ? candidates[0] : Unsupported("сигнатура локальной проверки не распознана однозначно");
    }

    private static bool GoNameEquals(byte[] data, int offset, string name, int limit)
    {
        if ((long)offset + name.Length >= limit || data[offset + name.Length] != 0) return false;
        for (int i = 0; i < name.Length; i++) if (data[offset + i] != (byte)name[i]) return false;
        return true;
    }

    private static Inspection Unsupported(string reason) { return new Inspection { offset = -1, reason = reason }; }
    private static int Checked(ulong value) { return checked((int)value); }
    private static ushort U16(byte[] data, int offset) { return BitConverter.ToUInt16(data, offset); }
    private static uint U32(byte[] data, int offset) { return BitConverter.ToUInt32(data, offset); }
    private static int I32(byte[] data, int offset) { return BitConverter.ToInt32(data, offset); }
    private static ulong U64(byte[] data, int offset) { return BitConverter.ToUInt64(data, offset); }
    private static bool At(byte[] data, int offset, byte[] expected)
    {
        if (offset < 0 || (long)offset + expected.Length > data.Length) return false;
        for (int i = 0; i < expected.Length; i++) if (data[offset + i] != expected[i]) return false;
        return true;
    }
    private static byte[] Slice(byte[] data, int offset, int length) { byte[] result = new byte[length]; Buffer.BlockCopy(data, offset, result, 0, length); return result; }
    private static byte[] ReadBinary(FileStream stream)
    {
        if (stream.Length < 256 || stream.Length > 536870912) throw new InvalidDataException("Неожиданный размер файла.");
        byte[] result = new byte[(int)stream.Length];
        int read = 0;
        while (read < result.Length)
        {
            int count = stream.Read(result, read, result.Length - read);
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }
        return result;
    }
    private static string Hash(byte[] data) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(data)); }
    private static string Hash(Stream stream) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(stream)); }
    private static string HashFile(string path) { using (var stream = File.OpenRead(path)) return Hash(stream); }
    private static string Hex(byte[] data) { return BitConverter.ToString(data).Replace("-", "").ToLowerInvariant(); }
    private static string PathKey(string path) { return Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())); }
    private static void SaveRecord(string path, BackupRecord record)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, Json.Serialize(record), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }

    private sealed class Section { public uint address; public int size; public int offset; }
    private sealed class Inspection { public int offset; public bool patched; public string reason; }
    public sealed class Result { public string path; public string status; public string message; public int? offset; public string backup; }
    public sealed class BackupRecord { public string target; public string backup; public string before; public string after; public int offset; public string createdAt; }
}

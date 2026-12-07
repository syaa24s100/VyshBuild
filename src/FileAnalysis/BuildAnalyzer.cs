using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace VyshBuild.FileAnalysis;


public static class BuildAnalyzer
{
    public const long MaxFileSize = 50L * 1024 * 1024;
    private const long MaxUnpacked = 200L * 1024 * 1024;
    private const int MaxEntries = 5000;
    private const long MaxSourceSize = 5L * 1024 * 1024;

    private static readonly Regex MainRx = new(@"static\s+(async\s+)?(void|int|Task|Task<int>|ValueTask|ValueTask<int>)\s+Main\s*\(", RegexOptions.Compiled);
    private static readonly string[] JunkDirs = { "bin", "obj", ".git", ".vs", ".idea", "node_modules" };

    public static List<Check> Analyze(string fileName, byte[] data)
    {
        var c = new List<Check>();
        if (data.Length == 0)
        {
            c.Add(Check.Fail("non-empty", "Файл пустой (0 КБ) — собирать нечего."));
            return c;
        }
        c.Add(Check.Pass("non-empty", $"Размер файла {data.Length} байт."));

        if (data.Length > MaxFileSize)
        {
            c.Add(Check.Fail("size-limit", $"Файл больше {MaxFileSize / 1024 / 1024} МБ."));
            return c;
        }

        var isZip = data.Length >= 4 && data[0] == 'P' && data[1] == 'K';
        if (isZip) AnalyzeZip(data, c);
        else if (fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) AnalyzeSingleSource(data, c);
        else c.Add(Check.Fail("format", "Неподдерживаемый формат: ожидается .zip с C#-проектом либо одиночный .cs файл."));
        return c;
    }

    private static void AnalyzeSingleSource(byte[] data, List<Check> c)
    {
        c.Add(Check.Pass("format", "Одиночный C#-файл."));
        var text = Encoding.UTF8.GetString(data);
        var err = CheckBalance(text);
        c.Add(err is null ? Check.Pass("syntax-balance", "Скобки и кавычки сбалансированы.")
                          : Check.Fail("syntax-balance", err));
        var hasEntry = MainRx.IsMatch(text) || Regex.IsMatch(text, @"^\s*(using\s|Console\.|var\s|await\s)", RegexOptions.Multiline);
        c.Add(hasEntry ? Check.Pass("entry-point", "Найдена точка входа / top-level statements.")
                       : Check.Warn("entry-point", "Точка входа не найдена (возможно, это библиотечный файл)."));
        c.Add(Check.Warn("project-file", "Нет .csproj — одиночный файл нельзя собрать без проекта."));
    }

    private static void AnalyzeZip(byte[] data, List<Check> c)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read); }
        catch (InvalidDataException ex)
        {
            c.Add(Check.Fail("format", "Архив повреждён и не открывается: " + ex.Message));
            return;
        }

        using (zip)
        {
            var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name))
                .ToDictionary(e => Norm(e.FullName), e => e, StringComparer.OrdinalIgnoreCase);
            c.Add(Check.Pass("format", $"ZIP-архив, файлов: {files.Count}."));

            // --- безопасность архива
            var unsafeNames = zip.Entries.Where(e => IsUnsafePath(e.FullName)).Select(e => e.FullName).Take(3).ToList();
            var total = zip.Entries.Sum(e => e.Length);
            if (unsafeNames.Count > 0)
            { c.Add(Check.Fail("zip-safety", "Небезопасные пути в архиве: " + string.Join(", ", unsafeNames))); return; }
            if (zip.Entries.Count > MaxEntries || total > MaxUnpacked)
            { c.Add(Check.Fail("zip-safety", $"Архив слишком большой после распаковки ({zip.Entries.Count} файлов, {total / 1024 / 1024} МБ).")); return; }
            c.Add(Check.Pass("zip-safety", "Пути корректны, размер в допустимых пределах."));

            bool IsJunk(string p) => p.Split('/').SkipLast(1).Any(s => JunkDirs.Contains(s, StringComparer.OrdinalIgnoreCase));
            var work = files.Keys.Where(p => !IsJunk(p)).ToList();

            // --- файлы проекта
            var csprojs = work.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
            var slns = work.Where(p => p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)).ToList();
            if (csprojs.Count == 0)
            {
                c.Add(Check.Fail("project-file", slns.Count > 0 ? "Есть .sln, но нет ни одного .csproj." : "Не найден ни .sln, ни .csproj."));
                return;
            }
            c.Add(Check.Pass("project-file", $"Проектов .csproj: {csprojs.Count}, решений .sln: {slns.Count}."));

            // --- валидность csproj, точки входа, ProjectReference
            var csFiles = work.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
            var invalid = new List<string>();
            var warnings = new List<string>();
            var noEntry = new List<string>();
            var missingRefs = new List<string>();
            var exeProjects = 0;

            foreach (var proj in csprojs)
            {
                XDocument doc;
                try { doc = XDocument.Parse(ReadText(files[proj]) ?? ""); }
                catch (Exception) { invalid.Add(proj + " (невалидный XML)"); continue; }
                var root = doc.Root;
                if (root is null || root.Name.LocalName != "Project") { invalid.Add(proj + " (корень не <Project>)"); continue; }

                var sdk = root.Attribute("Sdk")?.Value ?? "";
                if (sdk == "" && !doc.Descendants().Any(e => e.Name.LocalName == "Sdk")) warnings.Add(proj + ": не указан Sdk");
                if (!doc.Descendants().Any(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks"))
                    warnings.Add(proj + ": нет TargetFramework");

                var outType = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "OutputType")?.Value ?? "";
                var isExe = outType is "Exe" or "WinExe" || sdk.Contains(".Web") || sdk.Contains(".Worker");
                var dir = proj.Contains('/') ? proj[..proj.LastIndexOf('/')] : "";
                if (isExe)
                {
                    exeProjects++;
                    var own = csFiles.Where(p => dir == "" || p.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)).ToList();
                    var hasEntry = own.Any(p => Path.GetFileName(p).Equals("Program.cs", StringComparison.OrdinalIgnoreCase)) ||
                                   own.Any(p => files[p].Length <= MaxSourceSize && MainRx.IsMatch(ReadText(files[p]) ?? ""));
                    if (!hasEntry) noEntry.Add(proj);
                }

                foreach (var pr in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                {
                    var inc = pr.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(inc)) continue;
                    var target = Combine(dir, inc);
                    if (!files.ContainsKey(target)) missingRefs.Add($"{proj} → {inc}");
                }
            }

            c.Add(invalid.Count > 0 ? Check.Fail("csproj-valid", "Некорректные проекты: " + string.Join("; ", invalid))
                : warnings.Count > 0 ? Check.Warn("csproj-valid", string.Join("; ", warnings.Take(5)))
                : Check.Pass("csproj-valid", "Все .csproj — корректный XML с Sdk и TargetFramework."));

            c.Add(missingRefs.Count > 0 ? Check.Fail("project-references", "Ссылки на отсутствующие проекты: " + string.Join("; ", missingRefs.Take(5)))
                : Check.Pass("project-references", "Все ProjectReference указывают на файлы из архива."));

            if (exeProjects == 0) c.Add(Check.Pass("entry-point", "Исполняемых проектов нет (только библиотеки) — точка входа не требуется."));
            else c.Add(noEntry.Count > 0 ? Check.Fail("entry-point", "Нет точки входа (Program.cs / static Main) в: " + string.Join(", ", noEntry))
                : Check.Pass("entry-point", $"Точка входа найдена во всех исполняемых проектах ({exeProjects})."));

            // --- исходники
            if (csFiles.Count == 0) { c.Add(Check.Fail("sources", "В проекте нет ни одного .cs файла.")); return; }
            c.Add(Check.Pass("sources", $"Исходных файлов .cs: {csFiles.Count}."));

            var broken = new List<string>();
            foreach (var p in csFiles.Take(500))
            {
                if (files[p].Length > MaxSourceSize) continue;
                var err = CheckBalance(ReadText(files[p]) ?? "");
                if (err is not null) broken.Add($"{p}: {err}");
            }
            c.Add(broken.Count > 0 ? Check.Fail("syntax-balance", $"Несбалансированные файлы ({broken.Count}): " + string.Join("; ", broken.Take(3)))
                : Check.Pass("syntax-balance", "Во всех .cs скобки и кавычки сбалансированы."));

            // --- гигиена (не влияет на итог)
            var junk = files.Keys.Where(IsJunk).Select(p => p.Split('/').First(s => JunkDirs.Contains(s, StringComparer.OrdinalIgnoreCase))).Distinct().ToList();
            c.Add(junk.Count > 0 ? Check.Warn("clean-archive", "В архив попали служебные папки: " + string.Join(", ", junk))
                : Check.Pass("clean-archive", "Нет bin/obj/.git в архиве."));
            c.Add(work.Any(p => Path.GetFileName(p).StartsWith("README", StringComparison.OrdinalIgnoreCase))
                ? Check.Pass("readme", "README найден.") : Check.Warn("readme", "README отсутствует."));
        }
    }

    private static string Norm(string p) => p.Replace('\\', '/').TrimStart('/');

    private static bool IsUnsafePath(string p)
    {
        var n = p.Replace('\\', '/');
        return n.StartsWith('/') || n.Split('/').Contains("..") || Regex.IsMatch(n, @"^[A-Za-z]:");
    }

    private static string Combine(string dir, string rel)
    {
        var parts = new List<string>();
        foreach (var s in (dir + "/" + rel.Replace('\\', '/')).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..") { if (parts.Count == 0) return "../" + rel; parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(s);
        }
        return string.Join('/', parts);
    }

    private static string? ReadText(ZipArchiveEntry e)
    {
        if (e.Length > MaxSourceSize) return null;
        using var r = new StreamReader(e.Open(), Encoding.UTF8, true);
        return r.ReadToEnd();
    }

    /// <summary>Проверка баланса {} () [] с пропуском комментариев, строк и символьных литералов. null = всё ок.</summary>
    public static string? CheckBalance(string src)
    {
        var stack = new Stack<(char ch, int line)>();
        int i = 0, line = 1, n = src.Length;
        while (i < n)
        {
            var ch = src[i];
            if (ch == '\n') { line++; i++; continue; }
            if (ch == '/' && i + 1 < n && src[i + 1] == '/') { while (i < n && src[i] != '\n') i++; continue; }
            if (ch == '/' && i + 1 < n && src[i + 1] == '*')
            {
                var start = line; i += 2;
                while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/')) { if (src[i] == '\n') line++; i++; }
                if (i + 1 >= n) return $"незакрытый комментарий /* (строка {start})";
                i += 2; continue;
            }
            if (ch is '"' or '@' or '$')
            {
                var j = i; var verbatim = false;
                while (j < n && (src[j] == '@' || src[j] == '$')) { if (src[j] == '@') verbatim = true; j++; }
                if (j >= n || src[j] != '"') { i++; continue; }
                var q = 0; while (j + q < n && src[j + q] == '"') q++;
                if (q >= 3) // raw string
                {
                    var end = new string('"', q); var from = j + q;
                    var idx = src.IndexOf(end, from, StringComparison.Ordinal);
                    if (idx < 0) return $"незакрытая raw-строка (строка {line})";
                    line += src.AsSpan(from, idx - from).Count('\n');
                    i = idx + q; continue;
                }
                var sl = line; i = j + 1; var closed = false;
                while (i < n)
                {
                    var d = src[i];
                    if (d == '\n') { line++; if (!verbatim) break; }
                    else if (verbatim && d == '"') { if (i + 1 < n && src[i + 1] == '"') i++; else { closed = true; i++; break; } }
                    else if (!verbatim && d == '\\') i++;
                    else if (!verbatim && d == '"') { closed = true; i++; break; }
                    i++;
                }
                if (!closed) return $"незакрытая строка (строка {sl})";
                continue;
            }
            if (ch == '\'')
            {
                i++;
                while (i < n && src[i] != '\'' && src[i] != '\n') { if (src[i] == '\\') i++; i++; }
                if (i < n && src[i] == '\'') i++;
                continue;
            }
            if (ch is '{' or '(' or '[') stack.Push((ch, line));
            else if (ch is '}' or ')' or ']')
            {
                var want = ch switch { '}' => '{', ')' => '(', _ => '[' };
                if (stack.Count == 0) return $"лишняя '{ch}' (строка {line})";
                var top = stack.Pop();
                if (top.ch != want) return $"'{ch}' (строка {line}) не соответствует '{top.ch}' (строка {top.line})";
            }
            i++;
        }
        return stack.Count > 0 ? $"не закрыта '{stack.Peek().ch}' (строка {stack.Peek().line})" : null;
    }
}

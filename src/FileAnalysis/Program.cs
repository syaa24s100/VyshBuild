using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using VyshBuild.FileAnalysis;


var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 60 * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 60 * 1024 * 1024);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "VyshBuild — File Analysis Service", Version = "v1" }));
builder.Services.AddSingleton(new ReportRepository(builder.Configuration["Storage:Root"] ?? "/data"));

var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/health", () => Results.Ok(new { service = "file-analysis", status = "ok" }));

app.MapPost("/analyze", async (ReportRepository repo,
        [FromForm] Guid? submissionId, [FromForm] string? assignmentId, IFormFile? file) =>
    {
        if (submissionId is null || string.IsNullOrWhiteSpace(assignmentId) || file is null)
            return Results.BadRequest(new { error = "VALIDATION", message = "Fields 'submissionId', 'assignmentId' and 'file' are required." });

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        var data = ms.ToArray();

        var checks = BuildAnalyzer.Analyze(file.FileName, data);
        var failed = checks.Where(x => x.Status == "fail").ToList();
        var warns = checks.Count(x => x.Status == "warn");
        var ok = failed.Count == 0;
        var summary = ok
            ? $"Собирается (эвристика): {checks.Count(x => x.Status == "pass")} проверок пройдено" + (warns > 0 ? $", предупреждений: {warns}." : ".")
            : "Не собирается: " + string.Join("; ", failed.Select(f => f.Name));

        var report = new BuildReport(Guid.NewGuid(), submissionId.Value, assignmentId.Trim(), Path.GetFileName(file.FileName),
            data.LongLength, ok, ok ? "SUCCESS" : "FAILED", summary, checks, DateTimeOffset.UtcNow);
        repo.Add(report);
        return Results.Created($"/reports/{report.Id}", report);
    })
    .DisableAntiforgery()
    .WithSummary("Проанализировать файл «на собираемость» и сохранить build report");

app.MapGet("/reports", (string? assignmentId, ReportRepository repo) => Results.Ok(repo.List(assignmentId)))
    .WithSummary("Все отчёты (опционально по заданию)");

app.MapGet("/reports/{id:guid}", (Guid id, ReportRepository repo) =>
    repo.Get(id) is { } r ? Results.Ok(r) : NotFound($"Report {id} not found."))
    .WithSummary("Отчёт по id");

app.MapGet("/reports/by-submission/{submissionId:guid}", (Guid submissionId, ReportRepository repo) =>
    repo.LatestBySubmission(submissionId) is { } r ? Results.Ok(r) : NotFound($"No report for submission {submissionId}."))
    .WithSummary("Последний отчёт по сдаче");

app.MapGet("/reports/{id:guid}/card", (Guid id, ReportRepository repo) =>
    repo.Get(id) is { } r ? Results.Content(ReportCard.Render(r), "text/html; charset=utf-8") : NotFound($"Report {id} not found."))
    .WithSummary("HTML-«карточка билда»");

app.Run();

static IResult NotFound(string msg) => Results.NotFound(new { error = "REPORT_NOT_FOUND", message = msg });

public record Check(string Name, string Status, string Details)
{
    public static Check Pass(string n, string d) => new(n, "pass", d);
    public static Check Warn(string n, string d) => new(n, "warn", d);
    public static Check Fail(string n, string d) => new(n, "fail", d);
}

public record BuildReport(Guid Id, Guid SubmissionId, string AssignmentId, string FileName, long SizeBytes,
    bool Success, string Status, string Summary, List<Check> Checks, DateTimeOffset CreatedAt);

public sealed class ReportRepository
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly List<BuildReport> _items;

    public ReportRepository(string root)
    {
        Directory.CreateDirectory(root);
        _path = Path.Combine(root, "reports.json");
        _items = File.Exists(_path)
            ? JsonSerializer.Deserialize<List<BuildReport>>(File.ReadAllText(_path), Json.Opts) ?? new()
            : new();
    }

    public void Add(BuildReport r)
    {
        lock (_lock) { _items.Add(r); File.WriteAllText(_path, JsonSerializer.Serialize(_items, Json.Opts)); }
    }

    public List<BuildReport> List(string? assignmentId)
    { lock (_lock) return _items.Where(x => assignmentId is null || x.AssignmentId == assignmentId).OrderBy(x => x.CreatedAt).ToList(); }

    public BuildReport? Get(Guid id) { lock (_lock) return _items.FirstOrDefault(x => x.Id == id); }

    public BuildReport? LatestBySubmission(Guid submissionId)
    { lock (_lock) return _items.Where(x => x.SubmissionId == submissionId).MaxBy(x => x.CreatedAt); }
}

public static class ReportCard
{
    public static string Render(BuildReport r)
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        var color = r.Success ? "#1e8e3e" : "#d93025";
        sb.Append($@"<!doctype html><html lang=""ru""><meta charset=""utf-8""><title>Build {E(r.Id.ToString()[..8])}</title>
<style>body{{font-family:system-ui,sans-serif;background:#f4f6f8;margin:0;padding:32px}}
.card{{max-width:760px;margin:auto;background:#fff;border-radius:12px;box-shadow:0 2px 12px #0002;overflow:hidden}}
.head{{background:{color};color:#fff;padding:20px 28px}}.head h1{{margin:0;font-size:26px}}.head p{{margin:6px 0 0;opacity:.9}}
.body{{padding:20px 28px}}.row{{display:flex;gap:12px;padding:9px 0;border-bottom:1px solid #eee}}
.badge{{min-width:54px;text-align:center;border-radius:6px;font-size:12px;font-weight:700;padding:3px 0;color:#fff;height:fit-content}}
.pass{{background:#1e8e3e}}.warn{{background:#f9ab00}}.fail{{background:#d93025}}.n{{font-weight:600;min-width:150px}}.meta{{color:#666;font-size:13px}}</style>
<div class=""card""><div class=""head""><h1>{(r.Success ? "✅ BUILD SUCCESS" : "❌ BUILD FAILED")}</h1><p>{E(r.Summary)}</p></div><div class=""body"">
<p class=""meta"">Задание: <b>{E(r.AssignmentId)}</b> · Файл: <b>{E(r.FileName)}</b> ({r.SizeBytes} байт) · {r.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC<br>Сдача: {r.SubmissionId} · Отчёт: {r.Id}</p>");
        foreach (var c in r.Checks)
            sb.Append($@"<div class=""row""><span class=""badge {c.Status}"">{c.Status.ToUpperInvariant()}</span><span class=""n"">{E(c.Name)}</span><span>{E(c.Details)}</span></div>");
        sb.Append("</div></div></html>");
        return sb.ToString();
    }
}

public static class Json
{
    public static readonly System.Text.Json.JsonSerializerOptions Opts = new(System.Text.Json.JsonSerializerDefaults.Web);
}

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using VyshBuild.Gateway;



var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 60 * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 60 * 1024 * 1024);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "VyshBuild — API Gateway", Version = "v1",
    Description = "Единая точка входа: сдача работы, отчёты, аналитика по заданию. «Если зелёное — можно спать»." }));

var storeUrl = builder.Configuration["Services:Store"] ?? "http://file-storing:8080";
var analysisUrl = builder.Configuration["Services:Analysis"] ?? "http://file-analysis:8080";
builder.Services.AddHttpClient<StoreClient>(c => { c.BaseAddress = new Uri(storeUrl); c.Timeout = TimeSpan.FromSeconds(10); });
builder.Services.AddHttpClient<AnalysisClient>(c => { c.BaseAddress = new Uri(analysisUrl); c.Timeout = TimeSpan.FromSeconds(20); });

var app = builder.Build();

// Любое падение/недоступность сервиса, не обработанное в обработчике, превращается в понятный JSON, а не в голый 500.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (UpstreamUnavailableException ex)
    {
        ctx.Response.StatusCode = 503;
        await ctx.Response.WriteAsJsonAsync(Err.Unavailable(ex));
    }
    catch (UpstreamRejectedException ex)
    {
        ctx.Response.StatusCode = (int)ex.Status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(string.IsNullOrWhiteSpace(ex.Body)
            ? System.Text.Json.JsonSerializer.Serialize(new { error = "UPSTREAM_REJECTED", service = ex.Service, message = ex.Message })
            : ex.Body);
    }
});

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/", () => Results.Redirect("/swagger"));

app.MapGet("/health", async (CancellationToken ct) =>
{
    async Task<string> Ping(string url)
    {
        try { using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(2) }; return (await h.GetAsync(url + "/health", ct)).IsSuccessStatusCode ? "up" : "down"; }
        catch { return "down"; }
    }
    var (s, a) = (await Ping(storeUrl), await Ping(analysisUrl));
    return Results.Json(new { gateway = "up", fileStoring = s, fileAnalysis = a }, statusCode: s == "up" && a == "up" ? 200 : 503);
}).WithSummary("Состояние gateway и сервисов");

// ---- 1. Сдача: Gateway -> Store -> Analyze -> ответ
app.MapPost("/submissions", async (StoreClient store, AnalysisClient analysis, CancellationToken ct,
        [FromForm] string? student, [FromForm] string? assignmentId, IFormFile? file) =>
    {
        if (string.IsNullOrWhiteSpace(student) || string.IsNullOrWhiteSpace(assignmentId) || file is null)
            return Results.BadRequest(new ErrorBody("VALIDATION", "Нужны поля 'student', 'assignmentId' и 'file'.", null));

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var data = ms.ToArray();
        var name = Path.GetFileName(file.FileName);

        // шаг 1: сохранить. Если Store лежит — сдача НЕ принята, клиент получает 503 (middleware).
        var submission = await store.Save(student.Trim(), assignmentId.Trim(), name, data, ct);

        // шаг 2: проанализировать. Если Analyze лежит — сдача сохранена, отчёта пока нет → 202.
        try
        {
            var report = await analysis.Analyze(submission.Id, submission.AssignmentId, name, data, ct);
            return Results.Created($"/submissions/{submission.Id}", new SubmissionResult(submission, report, "ANALYZED", null));
        }
        catch (UpstreamUnavailableException ex)
        {
            return Results.Json(new SubmissionResult(submission, null, "SAVED_ANALYSIS_PENDING",
                new ErrorBody("ANALYSIS_UNAVAILABLE",
                    "Работа сохранена, но сервис анализа сейчас недоступен. Повторите анализ позже: POST /submissions/{id}/reanalyze.", "file-analysis")),
                statusCode: 202);
        }
    })
    .DisableAntiforgery()
    .WithSummary("Сдать работу (student, assignmentId, file): сохранить и сразу проанализировать");

app.MapPost("/submissions/{id:guid}/reanalyze", async (Guid id, StoreClient store, AnalysisClient analysis, CancellationToken ct) =>
{
    var s = await store.GetSubmission(id, ct);
    if (s is null) return Results.NotFound(new ErrorBody("SUBMISSION_NOT_FOUND", $"Сдача {id} не найдена.", "file-storing"));
    var data = await store.GetContent(s.Artifact.Id, ct);
    if (data is null) return Results.NotFound(new ErrorBody("ARTIFACT_NOT_FOUND", "Файл сдачи не найден в хранилище.", "file-storing"));
    var report = await analysis.Analyze(s.Id, s.AssignmentId, s.Artifact.FileName, data, ct);
    return Results.Ok(new SubmissionResult(s, report, "ANALYZED", null));
}).WithSummary("Повторно запустить анализ существующей сдачи (после падения Analyze)");

app.MapGet("/submissions/{id:guid}", async (Guid id, StoreClient store, AnalysisClient analysis, CancellationToken ct) =>
{
    var s = await store.GetSubmission(id, ct);
    if (s is null) return Results.NotFound(new ErrorBody("SUBMISSION_NOT_FOUND", $"Сдача {id} не найдена.", "file-storing"));
    try
    {
        var r = await analysis.GetBySubmission(id, ct);
        return Results.Ok(new SubmissionResult(s, r, r is null ? "SAVED_ANALYSIS_PENDING" : "ANALYZED", null));
    }
    catch (UpstreamUnavailableException ex)
    {
        return Results.Ok(new SubmissionResult(s, null, "SAVED_ANALYSIS_PENDING", Err.Unavailable(ex)));
    }
}).WithSummary("Сдача + её последний отчёт");

app.MapGet("/submissions/{id:guid}/artifact", async (Guid id, StoreClient store, CancellationToken ct) =>
{
    var s = await store.GetSubmission(id, ct);
    if (s is null) return Results.NotFound(new ErrorBody("SUBMISSION_NOT_FOUND", $"Сдача {id} не найдена.", "file-storing"));
    var data = await store.GetContent(s.Artifact.Id, ct);
    return data is null ? Results.NotFound(new ErrorBody("ARTIFACT_NOT_FOUND", "Файл не найден.", "file-storing"))
                        : Results.File(data, "application/octet-stream", s.Artifact.FileName);
}).WithSummary("Скачать исходник сдачи");

// ---- 2. Отчёты
app.MapGet("/reports/{id:guid}", async (Guid id, AnalysisClient analysis, CancellationToken ct) =>
    await analysis.Get(id, ct) is { } r ? Results.Ok(r)
        : Results.NotFound(new ErrorBody("REPORT_NOT_FOUND", $"Отчёт {id} не найден.", "file-analysis")))
    .WithSummary("Build report по id");

app.MapGet("/reports/{id:guid}/card", async (Guid id, AnalysisClient analysis, CancellationToken ct) =>
    await analysis.GetCard(id, ct) is { } html ? Results.Content(html, "text/html; charset=utf-8")
        : Results.NotFound(new ErrorBody("REPORT_NOT_FOUND", $"Отчёт {id} не найден.", "file-analysis")))
    .WithSummary("«Карточка билда» — HTML-визуализация отчёта");

// ---- 3. Аналитика по заданию для преподавателя
app.MapGet("/assignments/{assignmentId}/reports", async (string assignmentId, bool? latestOnly,
    StoreClient store, AnalysisClient analysis, CancellationToken ct) =>
{
    var summary = await AssignmentSummary.Build(assignmentId, latestOnly ?? false, store, analysis, ct);
    return Results.Ok(summary);
}).WithSummary("Сводка по заданию: статусы проверок и итоговый флаг «успешно / нет» (latestOnly=true — только последняя попытка студента)");

app.MapGet("/assignments/{assignmentId}/dashboard", async (string assignmentId, bool? latestOnly,
    StoreClient store, AnalysisClient analysis, CancellationToken ct) =>
{
    var summary = await AssignmentSummary.Build(assignmentId, latestOnly ?? false, store, analysis, ct);
    return Results.Content(Dashboard.Render(summary), "text/html; charset=utf-8");
}).WithSummary("HTML-панель со сводкой по заданию («светофор»)");

app.Run();

// ======================= модели ответов и сборка сводки =======================

public record ErrorBody(string Error, string Message, string? Service);
public record SubmissionResult(Submission Submission, BuildReport? Report, string Status, ErrorBody? Error);

public record SummaryItem(Guid SubmissionId, string? Student, int? Attempt, DateTimeOffset? SubmittedAt,
    Guid? ReportId, string Status, bool? Success, List<string> FailedChecks, string? Summary);
public record SummaryStats(int Submissions, int Analyzed, int Passed, int Failed, int Pending, bool AllPassed);
public record AssignmentReports(string AssignmentId, DateTimeOffset GeneratedAt, bool Partial, List<string> Warnings,
    SummaryStats Stats, List<SummaryItem> Items);

public static class Err
{
    public static ErrorBody Unavailable(UpstreamUnavailableException ex) =>
        new(ex.Service.ToUpperInvariant().Replace('-', '_') + "_UNAVAILABLE",
            $"Сервис '{ex.Service}' временно недоступен ({ex.Detail}). Попробуйте позже.", ex.Service);
}

public static class AssignmentSummary
{
    public static async Task<AssignmentReports> Build(string assignmentId, bool latestOnly,
        StoreClient store, AnalysisClient analysis, CancellationToken ct)
    {
        // Отчёты — ядро этого сценария: без Analyze ответа нет (503 через middleware).
        var reports = await analysis.List(assignmentId, ct);
        var latestBySub = reports.GroupBy(r => r.SubmissionId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.CreatedAt)!);

        // Метаданные (имена студентов) — из Store. Если он лежит — отдаём частичный ответ с предупреждением.
        var warnings = new List<string>();
        List<Submission>? subs = null;
        try { subs = await store.List(assignmentId, ct); }
        catch (UpstreamUnavailableException ex)
        { warnings.Add(Err.Unavailable(ex).Message + " Имена студентов и сдачи без отчётов не показаны."); }

        var items = new List<SummaryItem>();
        if (subs is not null)
        {
            if (latestOnly)
                subs = subs.GroupBy(s => s.Student.ToLowerInvariant()).Select(g => g.MaxBy(s => s.SubmittedAt)!).ToList();
            foreach (var s in subs.OrderBy(s => s.Student).ThenBy(s => s.Attempt))
                items.Add(Item(s.Id, s, latestBySub.GetValueOrDefault(s.Id)));
        }
        else
        {
            foreach (var r in latestBySub.Values.OrderBy(r => r.CreatedAt)) items.Add(Item(r.SubmissionId, null, r));
        }

        var analyzed = items.Count(i => i.Success is not null);
        var passed = items.Count(i => i.Success == true);
        var failed = items.Count(i => i.Success == false);
        var pending = items.Count - analyzed;
        var stats = new SummaryStats(items.Count, analyzed, passed, failed, pending, items.Count > 0 && failed == 0 && pending == 0);
        return new AssignmentReports(assignmentId, DateTimeOffset.UtcNow, subs is null, warnings, stats, items);
    }

    private static SummaryItem Item(Guid id, Submission? s, BuildReport? r) => new(id, s?.Student, s?.Attempt, s?.SubmittedAt,
        r?.Id, r is null ? "PENDING" : r.Status, r?.Success,
        r?.Checks.Where(c => c.Status == "fail").Select(c => c.Name).ToList() ?? new(), r?.Summary);
}

public static class Dashboard
{
    public static string Render(AssignmentReports a)
    {
        string E(string? s) => WebUtility.HtmlEncode(s ?? "—");
        var sb = new StringBuilder();
        var light = a.Stats.AllPassed ? ("#1e8e3e", "🟢 Можно спать") : a.Stats.Failed > 0 ? ("#d93025", "🔴 Есть красные билды") : ("#f9ab00", "🟡 Ждём результатов");
        sb.Append($@"<!doctype html><html lang=""ru""><meta charset=""utf-8""><title>ВышBuild — {E(a.AssignmentId)}</title>
<style>body{{font-family:system-ui,sans-serif;background:#f4f6f8;margin:0;padding:32px}}.w{{max-width:900px;margin:auto}}
.top{{background:{light.Item1};color:#fff;border-radius:12px;padding:22px 28px}}.top h1{{margin:0}}.top p{{margin:6px 0 0}}
table{{width:100%;border-collapse:collapse;background:#fff;border-radius:12px;overflow:hidden;margin-top:18px;box-shadow:0 2px 12px #0002}}
th,td{{padding:10px 14px;text-align:left;border-bottom:1px solid #eee}}th{{background:#14305a;color:#fff}}
.b{{padding:3px 10px;border-radius:6px;color:#fff;font-size:12px;font-weight:700}}.SUCCESS{{background:#1e8e3e}}.FAILED{{background:#d93025}}.PENDING{{background:#9aa0a6}}
.warn{{background:#fef7e0;border-left:4px solid #f9ab00;padding:10px 14px;margin-top:14px;border-radius:6px}}</style>
<div class=""w""><div class=""top""><h1>{light.Item2}</h1><p>Задание <b>{E(a.AssignmentId)}</b>: сдач {a.Stats.Submissions}, успешных {a.Stats.Passed}, провалено {a.Stats.Failed}, без отчёта {a.Stats.Pending}</p></div>");
        foreach (var w in a.Warnings) sb.Append($@"<div class=""warn"">⚠ {E(w)}</div>");
        sb.Append("<table><tr><th>Студент</th><th>Попытка</th><th>Статус</th><th>Итог</th><th>Отчёт</th></tr>");
        foreach (var i in a.Items)
            sb.Append($@"<tr><td>{E(i.Student)}</td><td>{i.Attempt?.ToString() ?? "—"}</td><td><span class=""b {i.Status}"">{i.Status}</span></td><td>{E(i.Summary)}</td><td>{(i.ReportId is { } rid ? $@"<a href=""/reports/{rid}/card"">карточка</a>" : "—")}</td></tr>");
        sb.Append("</table></div></html>");
        return sb.ToString();
    }
}

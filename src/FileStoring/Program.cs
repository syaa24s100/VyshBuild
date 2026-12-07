using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;


var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 60 * 1024 * 1024);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 60 * 1024 * 1024);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "VyshBuild — File Storing Service", Version = "v1" }));
builder.Services.AddSingleton(new SubmissionRepository(builder.Configuration["Storage:Root"] ?? "/data"));

var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/health", () => Results.Ok(new { service = "file-storing", status = "ok" }));

app.MapPost("/submissions", async (SubmissionRepository repo,
        [FromForm] string? student, [FromForm] string? assignmentId, IFormFile? file) =>
    {
        if (string.IsNullOrWhiteSpace(student) || string.IsNullOrWhiteSpace(assignmentId) || file is null)
            return Results.BadRequest(new { error = "VALIDATION", message = "Fields 'student', 'assignmentId' and 'file' are required." });

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        var s = repo.Add(student.Trim(), assignmentId.Trim(), file.FileName, file.ContentType, ms.ToArray());
        return Results.Created($"/submissions/{s.Id}", s);
    })
    .DisableAntiforgery()
    .WithSummary("Сохранить сдачу и файл (пустой файл тоже сохраняется — его забракует анализ)");

app.MapGet("/submissions", (string? assignmentId, SubmissionRepository repo) => Results.Ok(repo.List(assignmentId)))
    .WithSummary("Список сдач (опционально по заданию)");

app.MapGet("/submissions/{id:guid}", (Guid id, SubmissionRepository repo) =>
    repo.Get(id) is { } s ? Results.Ok(s) : Results.NotFound(new { error = "SUBMISSION_NOT_FOUND", message = $"Submission {id} not found." }))
    .WithSummary("Метаданные сдачи");

app.MapGet("/artifacts/{id:guid}/content", (Guid id, SubmissionRepository repo) =>
{
    var s = repo.FindByArtifact(id);
    var path = repo.ArtifactPath(id);
    if (s is null || !File.Exists(path))
        return Results.NotFound(new { error = "ARTIFACT_NOT_FOUND", message = $"Artifact {id} not found." });
    return Results.File(File.OpenRead(path), "application/octet-stream", s.Artifact.FileName);
}).WithSummary("Скачать сохранённый файл");

app.Run();

public record Artifact(Guid Id, string FileName, long SizeBytes, string Sha256);
public record Submission(Guid Id, string Student, string AssignmentId, DateTimeOffset SubmittedAt, int Attempt, Artifact Artifact);

public sealed class SubmissionRepository
{
    private readonly string _root;
    private readonly string _indexPath;
    private readonly object _lock = new();
    private readonly List<Submission> _items;

    public SubmissionRepository(string root)
    {
        _root = root;
        Directory.CreateDirectory(Path.Combine(root, "artifacts"));
        _indexPath = Path.Combine(root, "submissions.json");
        _items = File.Exists(_indexPath)
            ? JsonSerializer.Deserialize<List<Submission>>(File.ReadAllText(_indexPath), Json.Opts) ?? new()
            : new();
    }

    public string ArtifactPath(Guid id) => Path.Combine(_root, "artifacts", id.ToString("N") + ".bin");

    public Submission Add(string student, string assignmentId, string originalName, string? contentType, byte[] data)
    {
        var artifactId = Guid.NewGuid();
        File.WriteAllBytes(ArtifactPath(artifactId), data);
        var name = Path.GetFileName(originalName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) name = "upload.bin";
        lock (_lock)
        {
            var attempt = _items.Count(x => x.AssignmentId == assignmentId &&
                                            string.Equals(x.Student, student, StringComparison.OrdinalIgnoreCase)) + 1;
            var s = new Submission(Guid.NewGuid(), student, assignmentId, DateTimeOffset.UtcNow, attempt,
                new Artifact(artifactId, name, data.LongLength, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()));
            _items.Add(s);
            File.WriteAllText(_indexPath, JsonSerializer.Serialize(_items, Json.Opts));
            return s;
        }
    }

    public List<Submission> List(string? assignmentId)
    {
        lock (_lock)
            return _items.Where(x => assignmentId is null || x.AssignmentId == assignmentId)
                .OrderBy(x => x.SubmittedAt).ToList();
    }

    public Submission? Get(Guid id) { lock (_lock) return _items.FirstOrDefault(x => x.Id == id); }
    public Submission? FindByArtifact(Guid id) { lock (_lock) return _items.FirstOrDefault(x => x.Artifact.Id == id); }
}

public static class Json
{
    public static readonly System.Text.Json.JsonSerializerOptions Opts = new(System.Text.Json.JsonSerializerDefaults.Web);
}

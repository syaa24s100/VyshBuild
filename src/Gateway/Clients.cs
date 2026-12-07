using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VyshBuild.Gateway;

public record Artifact(Guid Id, string FileName, long SizeBytes, string Sha256);
public record Submission(Guid Id, string Student, string AssignmentId, DateTimeOffset SubmittedAt, int Attempt, Artifact Artifact);
public record Check(string Name, string Status, string Details);
public record BuildReport(Guid Id, Guid SubmissionId, string AssignmentId, string FileName, long SizeBytes,
    bool Success, string Status, string Summary, List<Check> Checks, DateTimeOffset CreatedAt);

/// <summary>Сервис недоступен (сеть/таймаут/5xx).</summary>
public class UpstreamUnavailableException(string service, string detail, Exception? inner = null)
    : Exception($"{service} unavailable: {detail}", inner)
{ public string Service { get; } = service; public string Detail { get; } = detail; }

/// <summary>Сервис ответил ошибкой клиента (4xx) — пробрасываем как есть.</summary>
public class UpstreamRejectedException(string service, HttpStatusCode status, string body)
    : Exception($"{service} returned {(int)status}")
{ public string Service { get; } = service; public HttpStatusCode Status { get; } = status; public string Body { get; } = body; }

public abstract class UpstreamClient(HttpClient http, string service)
{
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> make, CancellationToken ct)
    {
        try
        {
            var resp = await http.SendAsync(make(), HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode >= 500)
                throw new UpstreamUnavailableException(service, $"HTTP {(int)resp.StatusCode}");
            return resp;
        }
        catch (HttpRequestException ex) { throw new UpstreamUnavailableException(service, ex.Message, ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        { throw new UpstreamUnavailableException(service, "timeout", ex); }
    }

    protected async Task<T?> ReadJson<T>(HttpResponseMessage resp, bool nullOn404 = false)
    {
        if (resp.StatusCode == HttpStatusCode.NotFound && nullOn404) return default;
        if (!resp.IsSuccessStatusCode)
            throw new UpstreamRejectedException(service, resp.StatusCode, await resp.Content.ReadAsStringAsync());
        return await resp.Content.ReadFromJsonAsync<T>(Json);
    }

    protected static MultipartFormDataContent Form(Dictionary<string, string> fields, string fileName, byte[] data)
    {
        var form = new MultipartFormDataContent();
        foreach (var (k, v) in fields) form.Add(new StringContent(v), k);
        var file = new ByteArrayContent(data);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        return form;
    }
}

public sealed class StoreClient(HttpClient http) : UpstreamClient(http, "file-storing")
{
    private readonly HttpClient _http = http;

    public async Task<Submission> Save(string student, string assignmentId, string fileName, byte[] data, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Post, "/submissions")
        { Content = Form(new() { ["student"] = student, ["assignmentId"] = assignmentId }, fileName, data) }, ct);
        return (await ReadJson<Submission>(resp))!;
    }

    public async Task<Submission?> GetSubmission(Guid id, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/submissions/{id}"), ct);
        return await ReadJson<Submission>(resp, nullOn404: true);
    }

    public async Task<List<Submission>> List(string assignmentId, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/submissions?assignmentId={Uri.EscapeDataString(assignmentId)}"), ct);
        return await ReadJson<List<Submission>>(resp) ?? new();
    }

    public async Task<byte[]?> GetContent(Guid artifactId, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/artifacts/{artifactId}/content"), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw new UpstreamRejectedException("file-storing", resp.StatusCode, await resp.Content.ReadAsStringAsync());
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }
}

public sealed class AnalysisClient(HttpClient http) : UpstreamClient(http, "file-analysis")
{
    public async Task<BuildReport> Analyze(Guid submissionId, string assignmentId, string fileName, byte[] data, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Post, "/analyze")
        { Content = Form(new() { ["submissionId"] = submissionId.ToString(), ["assignmentId"] = assignmentId }, fileName, data) }, ct);
        return (await ReadJson<BuildReport>(resp))!;
    }

    public async Task<List<BuildReport>> List(string assignmentId, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/reports?assignmentId={Uri.EscapeDataString(assignmentId)}"), ct);
        return await ReadJson<List<BuildReport>>(resp) ?? new();
    }

    public async Task<BuildReport?> Get(Guid id, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/reports/{id}"), ct);
        return await ReadJson<BuildReport>(resp, nullOn404: true);
    }

    public async Task<BuildReport?> GetBySubmission(Guid submissionId, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/reports/by-submission/{submissionId}"), ct);
        return await ReadJson<BuildReport>(resp, nullOn404: true);
    }

    public async Task<string?> GetCard(Guid id, CancellationToken ct)
    {
        using var resp = await Send(() => new HttpRequestMessage(HttpMethod.Get, $"/reports/{id}/card"), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw new UpstreamRejectedException("file-analysis", resp.StatusCode, await resp.Content.ReadAsStringAsync());
        return await resp.Content.ReadAsStringAsync(ct);
    }
}

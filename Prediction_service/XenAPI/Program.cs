// ============================================================
// XenAPI — the DeviceCluster pipeline as an always-on web API
// ============================================================
// Same pipeline as DeviceClusterServiceApp (Logic.dll + Model.dll, predictions from
// the ML service over HTTP), but with no console: it listens for requests 24 hours a
// day and runs as a Windows service on SSSBPD01.
//
//   GET  /api/health                        service, ML service and SQL status (no key needed)
//   GET  /api/projects                      projects available in the source table
//   POST /api/predict/project/{code}        run one project already in SQL
//   POST /api/predict/devices               run devices sent as a JSON body
//   POST /api/predict/upload                run devices sent as an uploaded .json file
//
// The two POST /devices and /upload routes take the same JSON:
//   { "project_code": "A1825", "customer_code": "UGS", "data_ids": ["CR1201", "CR1202"] }
//
// Configuration (environment variable, or the same key in appsettings.json):
//   SQL_CONN              SQL Server connection string (REQUIRED; never put it in a file in git)
//   ML_SERVICE_URL        default http://127.0.0.1:8000  (the ML service on the same server)
//   XENAPI_KEY            if set, every /api call except /api/health needs header  X-Api-Key: <key>
//   SQL_SOURCE_TABLE / SQL_QUOTA_TABLE / SQL_REVIEW_QUEUE_TABLE / SQL_ASSIGNMENT_TABLE
//   Urls                  default http://0.0.0.0:5080
// ============================================================

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Logic;
using Logic.LogicAssignUser;
using Logic.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Win32;
using Model.ModelRequest;
using Model.Services;

var builder = WebApplication.CreateBuilder(args);

// No-op when run from a console / dotnet run, so the same build works for development.
builder.Host.UseWindowsService(o => o.ServiceName = "XenAPI");

var settings = new XenSettings(builder.Configuration);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new HttpClient { BaseAddress = new Uri(settings.MlServiceUrl), Timeout = TimeSpan.FromMinutes(10) });
builder.Services.AddSingleton<PipelineRunner>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.WriteIndented = true);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 10 * 1024 * 1024);

var app = builder.Build();

// ── API key (optional) ───────────────────────────────────────────────────
if (!string.IsNullOrEmpty(settings.ApiKey))
{
    byte[] expected = Encoding.UTF8.GetBytes(settings.ApiKey);
    app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path;
        if (path.StartsWithSegments("/api") && !path.StartsWithSegments("/api/health"))
        {
            byte[] given = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Api-Key"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(given, expected))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsJsonAsync(new { error = "Missing or wrong X-Api-Key header." });
                return;
            }
        }
        await next();
    });
}

app.MapGet("/", () => Results.Json(new
{
    service = "XenAPI",
    endpoints = new[]
    {
        "GET  /api/health",
        "GET  /api/projects",
        "POST /api/predict/project/{projectCode}",
        "POST /api/predict/devices   (JSON body)",
        "POST /api/predict/upload    (multipart form, field 'file' = .json)"
    },
    jsonFormat = DeviceRequestJson.ExpectedFormat
}));

app.MapGet("/api/health", async (PipelineRunner runner) => Results.Json(await runner.HealthAsync()));

app.MapGet("/api/projects", (PipelineRunner runner) =>
    Guard(async () =>
    {
        var projects = await runner.ListProjectsAsync();
        return Results.Json(projects.Select(p => new { projectCode = p.ProjectCode, customerCode = p.CustomerCode }));
    }));

app.MapPost("/api/predict/project/{projectCode}", (string projectCode, PipelineRunner runner) =>
    Guard(async () => Results.Json(await runner.RunProjectAsync(projectCode.Trim().ToUpperInvariant()))));

app.MapPost("/api/predict/devices", (HttpRequest request, PipelineRunner runner) =>
    Guard(async () =>
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var devices = DeviceRequestJson.Parse(await reader.ReadToEndAsync());
        return Results.Json(await runner.RunDevicesAsync(devices));
    }));

app.MapPost("/api/predict/upload", (HttpRequest request, PipelineRunner runner) =>
    Guard(async () =>
    {
        if (!request.HasFormContentType)
            throw new FormatException("Send the file as multipart/form-data with the file in a field named 'file'.");

        var form = await request.ReadFormAsync();
        var file = form.Files["file"] ?? form.Files.FirstOrDefault()
            ?? throw new FormatException("No file was uploaded. Use a form field named 'file'.");

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
        var devices = DeviceRequestJson.Parse(await reader.ReadToEndAsync());
        return Results.Json(await runner.RunDevicesAsync(devices));
    }));

app.Run();

// Turns the failures a caller can cause or fix into clear status codes; anything else is a 500
// whose details stay in the log instead of going back to the client.
async Task<IResult> Guard(Func<Task<IResult>> action)
{
    try { return await action(); }
    catch (FormatException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
    catch (NotFoundException ex) { return Results.Json(new { error = ex.Message }, statusCode: 404); }
    catch (UnprocessableException ex) { return Results.Json(new { error = ex.Message }, statusCode: 422); }
    catch (HttpRequestException ex)
    {
        app.Logger.LogError(ex, "ML service call failed");
        return Results.Json(new { error = "The ML prediction service is not reachable." }, statusCode: 502);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled error while running the pipeline");
        return Results.Json(new { error = "Internal error. See the service log." }, statusCode: 500);
    }
}

// ── Types ────────────────────────────────────────────────────────────────

sealed class NotFoundException(string message) : Exception(message);
sealed class UnprocessableException(string message) : Exception(message);

sealed class XenSettings
{
    public string MlServiceUrl { get; }
    public string SqlConnection { get; }
    public string SourceTable { get; }
    public string QuotaTable { get; }
    public string ReviewQueueTable { get; }
    public string AssignmentTable { get; }
    public string ApiKey { get; }

    public XenSettings(IConfiguration c)
    {
        string Get(string env, string key, string fallback) =>
            Environment.GetEnvironmentVariable(env) ?? c[key] ?? fallback;

        MlServiceUrl = Get("ML_SERVICE_URL", "MlService:Url", "http://127.0.0.1:8000");
        SourceTable = Get("SQL_SOURCE_TABLE", "Sql:SourceTable", "DummyTestingData");
        QuotaTable = Get("SQL_QUOTA_TABLE", "Sql:QuotaTable", "dbo.PatternCluster");
        ReviewQueueTable = Get("SQL_REVIEW_QUEUE_TABLE", "Sql:ReviewQueueTable", "dbo.DeviceReviewQueue");
        AssignmentTable = Get("SQL_ASSIGNMENT_TABLE", "Sql:AssignmentTable", "dbo.OutputDeviceAssignment");
        ApiKey = Get("XENAPI_KEY", "ApiKey", "");

        // Env var first (how the Windows service gets it), then config, then the per-user registry
        // value the console apps use — that last one only works when running as that user.
        string? conn = Environment.GetEnvironmentVariable("SQL_CONN") ?? c["ConnectionStrings:XenCreator"];
        if (string.IsNullOrWhiteSpace(conn))
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\XenxibleIdentifier");
            conn = key?.GetValue("connectionstring") as string;
        }
        SqlConnection = !string.IsNullOrWhiteSpace(conn)
            ? conn
            : throw new InvalidOperationException(
                "No SQL connection string. Set the SQL_CONN environment variable (machine level for the Windows service).");
    }
}

sealed record RunSummary(int TotalDevices, int Assigned, int UnknownPrediction, int Unallocated, int ClusterGroups);

sealed record RunResponse(
    string ProjectCode,
    string CustomerCode,
    double ElapsedSeconds,
    RunSummary Summary,
    List<DeviceResult> AssignedDevices,
    List<DeviceResult> UnknownPredictionDevices,
    List<DeviceResult> UnallocatedDevices,
    List<ClusterGroup> ClusterGroups);

sealed class PipelineRunner(XenSettings s, HttpClient http, ILogger<PipelineRunner> log)
{
    // Two runs of the same project would write the same MERGE rows at the same time; run them
    // one after the other instead. Different projects still run in parallel.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<List<(string ProjectCode, string CustomerCode)>> ListProjectsAsync() =>
        await new PythonSQL(s.SqlConnection).ListAvailableProjectsAsync(s.SourceTable);

    public async Task<object> HealthAsync()
    {
        string ml = "unreachable";
        bool modelsLoaded = false;
        try
        {
            using var resp = await http.GetAsync("/ml-device-identifier");
            ml = resp.IsSuccessStatusCode ? "ok" : $"http {(int)resp.StatusCode}";
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                modelsLoaded = doc.RootElement.TryGetProperty("pipeline_loaded", out var p) && p.GetBoolean();
            }
        }
        catch (Exception ex) { log.LogWarning(ex, "Health check: ML service unreachable"); }

        string sql = "unreachable";
        try
        {
            await using var conn = new SqlConnection(s.SqlConnection);
            await conn.OpenAsync();
            sql = "ok";
        }
        catch (Exception ex) { log.LogWarning(ex, "Health check: SQL unreachable"); }

        return new
        {
            status = ml == "ok" && modelsLoaded && sql == "ok" ? "ok" : "degraded",
            mlService = ml,
            mlModelsLoaded = modelsLoaded,
            sql,
            time = DateTime.Now
        };
    }

    public Task<RunResponse> RunProjectAsync(string projectCode) =>
        RunLockedAsync(projectCode, async (sqlReader, client, logic) =>
        {
            try
            {
                return await DevicePipeline.RunAsync(
                    sqlReader, client, logic, s.SourceTable, s.QuotaTable,
                    Path.Combine(AppContext.BaseDirectory, "data"), projectCode);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("No data found", StringComparison.Ordinal))
            {
                throw new NotFoundException($"Project '{projectCode}' was not found in {s.SourceTable}.");
            }
        });

    public async Task<RunResponse> RunDevicesAsync(DevicePredictRequest devices)
    {
        // Fail on a missing quota pattern before spending time on predictions.
        try { await QuotaCatalog.LoadQuotasFromDbAsync(s.SqlConnection, s.QuotaTable, devices.customer_code); }
        catch (InvalidOperationException)
        {
            throw new UnprocessableException(
                $"No quota pattern for customer '{devices.customer_code}' in {s.QuotaTable}. Add one first, or fix customer_code.");
        }

        return await RunLockedAsync(devices.project_code, (sqlReader, client, logic) =>
            DevicePipeline.RunAsync(sqlReader, client, logic, s.QuotaTable, devices));
    }

    private async Task<RunResponse> RunLockedAsync(
        string projectCode,
        Func<PythonSQL, IPredictionClient, LogicAssignment, Task<DevicePipelineResult>> run)
    {
        var gate = _locks.GetOrAdd(projectCode, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var sw = Stopwatch.StartNew();
            var result = await run(
                new PythonSQL(s.SqlConnection),
                new HttpPredictionClient(http),          // does not own http, so it is not disposed
                new LogicAssignment(s.SqlConnection, s.ReviewQueueTable, s.AssignmentTable));
            sw.Stop();

            log.LogInformation("Project {Project}: {Total} devices, {Assigned} assigned, {Unknown} unknown, {Unallocated} unallocated in {Secs:F1}s",
                result.Request.project_code, result.PipelineResults.Count, result.AssignedDevices.Count,
                result.UnknownPredictionDevices.Count, result.UnallocatedDevices.Count, sw.Elapsed.TotalSeconds);

            return new RunResponse(
                result.Request.project_code,
                result.Request.customer_code,
                Math.Round(sw.Elapsed.TotalSeconds, 2),
                new RunSummary(result.PipelineResults.Count, result.AssignedDevices.Count,
                    result.UnknownPredictionDevices.Count, result.UnallocatedDevices.Count, result.ClusterGroups.Count),
                result.AssignedDevices,
                result.UnknownPredictionDevices,
                result.UnallocatedDevices,
                result.ClusterGroups);
        }
        finally { gate.Release(); }
    }
}

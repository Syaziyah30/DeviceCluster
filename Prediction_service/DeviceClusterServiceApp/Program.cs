// ============================================================
// DeviceClusterServiceApp
// ============================================================
// Same inputs, same reports and same expected output as the original
// DeviceClusterConsoleApp — but the predictions come from the FastAPI
// service over HTTP instead of launching python.exe as a subprocess.
//
// Everything below the prediction step (quota allocation, floating split,
// cluster grouping, both SQL writes) runs on the exact same Logic.dll code
// the original app uses. Only the transport changed.
//
// Start the service first (on this PC or a server):
//     python -m uvicorn service:app --host 0.0.0.0 --port 8000
//
// Point at it and run:
//     $env:ML_SERVICE_URL = "http://128.100.8.213:8000"
//     DeviceClusterServiceApp.exe A9998
//     DeviceClusterServiceApp.exe A9998 --unattended     (no prompts)
// ============================================================

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Win32;
using Logic;
using Logic.LogicAssignUser;
using Logic.Models;
using Model.ModelRequest;
using Model.ModelResult;
using Model.Services;

namespace DeviceClusterServiceApp;

internal static class Program
{
    private const string REGISTRY_PATH = @"SOFTWARE\XenxibleIdentifier";

    private static readonly string SERVICE_URL =
        Environment.GetEnvironmentVariable("ML_SERVICE_URL") ?? "http://127.0.0.1:8000";

    private static readonly string SQL_SOURCE_TABLE =
        Environment.GetEnvironmentVariable("SQL_SOURCE_TABLE") ?? "DummyTestingData";
    private static readonly string SQL_QUOTA_TABLE =
        Environment.GetEnvironmentVariable("SQL_QUOTA_TABLE") ?? "dbo.PatternCluster";
    private static readonly string SQL_REVIEW_QUEUE_TABLE =
        Environment.GetEnvironmentVariable("SQL_REVIEW_QUEUE_TABLE") ?? "dbo.DeviceReviewQueue";
    private static readonly string SQL_ASSIGNMENT_TABLE =
        Environment.GetEnvironmentVariable("SQL_ASSIGNMENT_TABLE") ?? "dbo.OutputDeviceAssignment";

    private static readonly string SQL_OUTPUT_DIR =
        Path.Combine(AppContext.BaseDirectory, "data");

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    private static readonly HttpClient Http = new()
    {
        BaseAddress = new Uri(SERVICE_URL),
        Timeout = TimeSpan.FromMinutes(10)
    };

    private static bool _unattended;

    private static async Task<int> Main(string[] args)
    {
        _unattended = args.Any(a => a.Equals("--unattended", StringComparison.OrdinalIgnoreCase));
        string? projectCodeArg = args.FirstOrDefault(a => !a.StartsWith("--"))?.Trim().ToUpper();

        Console.WriteLine("============================================================");
        Console.WriteLine(" DeviceCluster — predictions via HTTP service");
        Console.WriteLine("============================================================");
        Console.WriteLine($" Service : {SERVICE_URL}");
        Console.WriteLine($" Mode    : {(_unattended ? "unattended" : "interactive")}");
        Console.WriteLine();

        try
        {
            if (!await ServiceIsReachableAsync()) return 1;

            string sqlConn = GetConnectionString();
            var sqlReader = new PythonSQL(sqlConn);
            var logic = new LogicAssignment(sqlConn, SQL_REVIEW_QUEUE_TABLE, SQL_ASSIGNMENT_TABLE);

            // Where the device IDs come from:
            //   - ProjectCode passed as an argument (automation) -> default source table
            //   - otherwise an interactive menu: pick a listed project, look up any
            //     project code (optionally in another table), or type device IDs by hand.
            string projectCode;
            string sourceTable = SQL_SOURCE_TABLE;
            DevicePredictRequest? manualRequest = null;

            if (!string.IsNullOrWhiteSpace(projectCodeArg))
            {
                projectCode = projectCodeArg;
            }
            else if (_unattended)
            {
                throw new InvalidOperationException(
                    "--unattended requires a ProjectCode to also be passed as an argument.");
            }
            else
            {
                var selection = await ChooseInputAsync(sqlReader, sqlConn);
                if (selection is null)
                {
                    Console.WriteLine("Exited - nothing was processed.");
                    return 0;
                }

                projectCode = selection.ProjectCode;
                sourceTable = selection.SourceTable;
                manualRequest = selection.Manual;
            }

            if (manualRequest is null)
                Console.WriteLine($"[Step 1/6] Loading reference data for project '{projectCode}' from SQL Server ({sourceTable})...");
            else
                Console.WriteLine($"[Step 1/6] Using {manualRequest.data_ids.Count} device ID(s) typed in for project '{projectCode}'...");

            var total = Stopwatch.StartNew();

            // ── STEPS 1-6: one call, with predictions served over HTTP ───
            // This is the same DevicePipeline.RunAsync that DeviceClusterConsoleApp
            // calls. The only difference is the client handed to it: this app passes
            // HttpPredictionClient, the console app passes PythonClient.
            //
            // Until IPredictionClient existed, RunAsync took PythonClient directly and
            // could only ever run Python locally, so this whole sequence had to be
            // written out here by hand - a second copy of the pipeline that could
            // drift away from the first. That copy is what this call replaces.
            var predictionClient = new HttpPredictionClient(Http);

            var callbacks = new DevicePipelineCallbacks
            {
                OnProjectLoaded = (req, outputPath) =>
                {
                    if (!string.IsNullOrEmpty(outputPath))
                        Console.WriteLine($"[Step 1/6] Reference data saved \u2192 {outputPath}\n");
                    Console.WriteLine($"[Step 1/6] Project detected : {req.project_code} ({req.customer_code})");
                    Console.WriteLine($"[Step 1/6] Loaded {req.data_ids.Count} device IDs\n");
                },

                OnDeviceTypesPredicted = (typeResults, secs) =>
                {
                    Console.WriteLine("[Step 2/6] Predicting device types...");
                    PrintDeviceTypeTable(typeResults);
                    Console.WriteLine($"Time taken: {secs:F2} secs  (HTTP)");
                    Pause("\nPress Enter to predict Section + Cluster...");
                },

                OnSectionsPredicted = (results, lookup, secs) =>
                {
                    Console.WriteLine("[Step 3/6] Predicting sections...");
                    PrintSectionTable(results, lookup);
                    Console.WriteLine($"Time taken: {secs:F2} secs  (HTTP)");
                    Pause("\nPress Enter to predict Cluster...");
                },

                OnClustersPredicted = (results, lookup, secs) =>
                {
                    Console.WriteLine("[Step 3/6] Predicting clusters...");
                    PrintClusterTable(results, lookup);
                    Console.WriteLine($"Time taken: {secs:F2} secs  (HTTP)");
                    Pause("\nPress Enter to run quota allocation...");
                },

                OnQuotaAllocated = (quotas, allocation) =>
                {
                    Console.WriteLine("\n[Step 3.5/6] Running quota-constrained cluster allocation...");
                    ClusterQuotaAllocator.PrintFulfilledReport(quotas, allocation.VacancyReport);
                    ClusterQuotaAllocator.PrintVacancyReport(allocation.VacancyReport);
                    Console.WriteLine($"[Step 3.5/6] {allocation.Assigned.Count} assigned, {allocation.Floating.Count} floating\n");
                },

                OnFloatingSplit = (floatingDevices, unknown, unalloc) =>
                {
                    if (floatingDevices.Count == 0)
                    {
                        Console.WriteLine("[Step 3.5/6] No floating devices - all predictions claimed by quota allocation.\n");
                        return;
                    }

                    Console.WriteLine($"[Step 3.5/6] {floatingDevices.Count} floating device ID(s) - not claimed by any quota bucket:\n");
                    Console.WriteLine($"{"Customer",-10} | {"ProjectCode",-12} | {"DeviceId",-25} | {"DeviceType",-25} | {"PredictedSection",-15} | {"PredictedCluster",-15}");
                    Console.WriteLine(new string('-', 130));
                    foreach (var d in floatingDevices)
                        Console.WriteLine($"{d.Customer,-10} | {d.ProjectCode,-12} | {d.DeviceId,-25} | " +
                                          $"{d.DeviceType,-25} | {d.Section,-15} | {d.Cluster,-15}");
                    Console.WriteLine();
                },

                OnClusterGroupsBuilt = (assignedDevices, groups) =>
                {
                    Pause("\nPress Enter to run Logic...");
                    Console.WriteLine("\n[Step 4/6] Passing results into Logic.dll...");
                    Console.WriteLine($"[Step 4/6] {assignedDevices.Count} devices passed into Logic.dll\n");
                    Console.WriteLine("[Step 5/6] Building cluster groups...");
                    Console.WriteLine($"[Step 5/6] {groups.Count} cluster groups built\n");
                    Console.WriteLine("[Step 6/6] Printing cluster grouping table...");
                    logic.PrintClusterTable(groups);
                }
            };

            var result = manualRequest is null
                ? await DevicePipeline.RunAsync(
                    sqlReader, predictionClient, logic,
                    sourceTable, SQL_QUOTA_TABLE, SQL_OUTPUT_DIR,
                    projectCode, callbacks)
                : await DevicePipeline.RunAsync(
                    sqlReader, predictionClient, logic,
                    SQL_QUOTA_TABLE, manualRequest,
                    callbacks: callbacks);

            var assigned = result.AssignedDevices;
            var unknownPrediction = result.UnknownPredictionDevices;
            var unallocated = result.UnallocatedDevices;
            var clusterGroups = result.ClusterGroups;

            // ── STEP 7: unallocated dump table ────────────────────────────
            Console.WriteLine($"\n[Step 7] Unallocated devices pending manual assignment on [Date: {DateTime.Now:yyyy-MM-dd}]:\n");
            if (unallocated.Count == 0)
            {
                Console.WriteLine("[Step 7] No unallocated devices found.\n");
            }
            else
            {
                Console.WriteLine($"{"DumpedAt",-10} | {"Customer",-10} | {"ProjectCode",-12} | {"DeviceId",-25} | {"DeviceType",-25} | {"PredictedSection",-15} | {"PredictedCluster",-15}");
                Console.WriteLine(new string('-', 130));
                foreach (var u in unallocated)
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss,-10} | {u.Customer,-10} | {u.ProjectCode,-12} | " +
                                      $"{u.DeviceId,-25} | {u.DeviceType,-25} | {u.Section,-15} | {u.Cluster,-15}");
                Console.WriteLine($"\n[Step 7] Total unallocated: {unallocated.Count} devices → saved to {SQL_REVIEW_QUEUE_TABLE}\n");
            }

            total.Stop();

            // ── SUMMARY + verification ────────────────────────────────────
            Console.WriteLine("============================================================");
            Console.WriteLine(" RESULT");
            Console.WriteLine("============================================================");
            Console.WriteLine($"  Predictions from : {SERVICE_URL}");
            Console.WriteLine($"  Total devices    : {result.PipelineResults.Count}");
            Console.WriteLine($"  Assigned         : {assigned.Count}");
            Console.WriteLine($"  Unknown          : {unknownPrediction.Count}");
            Console.WriteLine($"  Unallocated      : {unallocated.Count}");
            Console.WriteLine($"  Cluster groups   : {clusterGroups.Count}");
            Console.WriteLine($"  Elapsed          : {total.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine();

            Compare(projectCode, assigned.Count, unknownPrediction.Count, unallocated.Count);
            return 0;
        }
        catch (HttpRequestException ex)
        {
            Console.WriteLine();
            Console.WriteLine($"[!] Cannot reach the prediction service at {SERVICE_URL}");
            Console.WriteLine($"    {ex.Message}");
            Console.WriteLine("    Start it with:");
            Console.WriteLine("      python -m uvicorn service:app --host 0.0.0.0 --port 8000");
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"[!] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    // ── PRINT HELPERS — same formats as the original console app ─────────

    private static void PrintDeviceTypeTable(List<DeviceTypeResult> results)
    {
        Console.WriteLine("\n===== STEP 2: DEVICE TYPE =====\n");
        Console.WriteLine($"{"Customer",-12} | {"Device ID",-25} | {"Device Type",-25} | {"Confidence",10}");
        Console.WriteLine(new string('-', 80));
        foreach (var r in results)
        {
            string conf = r.confidence.HasValue ? r.confidence.Value.ToString("F3") : "N/A";
            Console.WriteLine($"{r.customer,-12} | {r.data_id,-25} | {r.data_type,-25} | {conf,10}");
        }
    }

    private static void PrintSectionTable(List<PipelineResult> results, Dictionary<string, string> lookup)
    {
        Console.WriteLine("\n===== STEP 3: SECTION =====\n");
        Console.WriteLine($"{"Customer",-12} | {"Device ID",-25} | {"Device Type",-25} | {"Section",-20} | {"Confidence %",12}");
        Console.WriteLine(new string('-', 110));
        foreach (var r in results)
        {
            string devType = lookup.TryGetValue(r.DEVICE_ID, out var dt) ? dt : "N/A";
            string conf = r.SECTION_CONFIDENCE.HasValue ? r.SECTION_CONFIDENCE.Value.ToString("F2") + "%" : "N/A";
            Console.WriteLine($"{r.CUSTOMER,-12} | {r.DEVICE_ID,-25} | {devType,-25} | {r.PREDICTED_SECTION,-20} | {conf,12}");
        }
    }

    private static void PrintClusterTable(List<PipelineResult> results, Dictionary<string, string> lookup)
    {
        Console.WriteLine("\n===== STEP 3: CLUSTER =====\n");
        Console.WriteLine($"{"Customer",-12} | {"Device ID",-25} | {"Device Type",-25} | {"Section",-20} | {"Cluster",-20} | {"Confidence %",12}");
        Console.WriteLine(new string('-', 130));
        foreach (var r in results)
        {
            string devType = lookup.TryGetValue(r.DEVICE_ID, out var dt) ? dt : "N/A";
            string conf = r.CLUSTER_CONFIDENCE.HasValue ? r.CLUSTER_CONFIDENCE.Value.ToString("F2") + "%" : "N/A";
            Console.WriteLine($"{r.CUSTOMER,-12} | {r.DEVICE_ID,-25} | {devType,-25} | {r.PREDICTED_SECTION,-20} | {r.PREDICTED_CLUSTER,-20} | {conf,12}");
        }
    }

    private static void Pause(string message)
    {
        if (_unattended) return;
        Console.Write(message);
        Console.ReadLine();
    }

    // Console.ReadLine() returns null at end-of-stream - no console attached, stdin
    // redirected from an empty source, or a closed pipe. The loop below re-prompts on
    // blank input, and IsNullOrWhiteSpace cannot tell null (no input will ever arrive)
    // from "" (the user pressed Enter), so at end-of-stream it would spin forever.
    private static string ReadLineOrFail()
    {
        string? line = Console.ReadLine();

        if (line is null)
            throw new InvalidOperationException(
                "No console input is available while prompting for a Project Code. " +
                "Pass it as a command-line argument, or run with --unattended and a ProjectCode.");

        return line;
    }

    // Keeps asking until non-blank input, or returns null if the user types "E" to exit.
    private static string? PromptRequiredText(string prompt, string fieldName = "Project Code")
    {
        while (true)
        {
            Console.Write(prompt);
            string? input = ReadLineOrFail().Trim();

            if (!string.IsNullOrWhiteSpace(input))
            {
                if (input.Equals("E", StringComparison.OrdinalIgnoreCase)) return null;
                return input.ToUpper();
            }

            Console.WriteLine($"[OUTPUT RESULT] Invalid input. {fieldName} cannot be blank. (Type E to go back)\n");
        }
    }

    // ── INPUT MENU ────────────────────────────────────────────────────────

    // What the user chose. Manual is set only for option 3; for options 1 and 2 the
    // pipeline reads the devices from SourceTable by ProjectCode.
    private sealed record InputSelection(string ProjectCode, string SourceTable, DevicePredictRequest? Manual);

    // Table names are spliced into SQL text (they cannot be parameters), so anything typed
    // at the prompt is limited to plain identifiers: dbo.MyTable, [dbo].[MyTable], MyTable.
    private static readonly System.Text.RegularExpressions.Regex SafeTableName =
        new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$|^\[[^\[\]]+\](\.\[[^\[\]]+\])?$");

    // Returns null when the user chooses to exit. Typing E at any sub-prompt goes back here.
    private static async Task<InputSelection?> ChooseInputAsync(PythonSQL sqlReader, string sqlConn)
    {
        while (true)
        {
            Console.WriteLine("How do you want to select the devices?");
            Console.WriteLine($"  1) Pick an available project   (projects already in {SQL_SOURCE_TABLE})");
            Console.WriteLine( "  2) Enter a project code        (Any project available in SQL, optionally in another table)");
            Console.WriteLine( "  3) Type a list of device IDs   (State the customer name + project code + DeviceID)");
            Console.WriteLine( "  E) Exit");
            Console.WriteLine();
            Console.Write("Choice: ");

            string choice = ReadLineOrFail().Trim().ToUpper();
            Console.WriteLine();

            InputSelection? selection = choice switch
            {
                "1" => await ChooseListedProjectAsync(sqlReader),
                "2" => await ChooseLookupProjectAsync(sqlReader),
                "3" => await ChooseManualDevicesAsync(sqlConn),
                "E" => null,
                _ => Invalid()
            };

            if (choice == "E") return null;
            if (selection is not null) return selection;
            Console.WriteLine();

            static InputSelection? Invalid()
            {
                Console.WriteLine("[OUTPUT RESULT] Please enter 1, 2, 3 or E.");
                return null;
            }
        }
    }

    // Option 1: show what is in the default table and accept only a code from that list.
    private static async Task<InputSelection?> ChooseListedProjectAsync(PythonSQL sqlReader)
    {
        var projects = await sqlReader.ListAvailableProjectsAsync(SQL_SOURCE_TABLE);
        if (projects.Count == 0)
        {
            Console.WriteLine($"[OUTPUT RESULT] No projects found in {SQL_SOURCE_TABLE}.");
            return null;
        }

        Console.WriteLine("Project Available:");
        foreach (var (code, customer) in projects)
            Console.WriteLine($"  {code} ({customer})");
        Console.WriteLine();

        while (true)
        {
            string? code = PromptRequiredText("Enter Project Code to process (E = back): ");
            if (code is null) return null;

            if (projects.Any(p => p.ProjectCode.Equals(code, StringComparison.OrdinalIgnoreCase)))
                return new InputSelection(code, SQL_SOURCE_TABLE, null);

            Console.WriteLine($"[OUTPUT RESULT] '{code}' is not in the list above. Try again, or use option 2 to look it up.\n");
        }
    }

    // Option 2: any project code, checked against SQL before the pipeline starts so a typo
    // fails here with a clear message instead of after the service has been called.
    private static async Task<InputSelection?> ChooseLookupProjectAsync(PythonSQL sqlReader)
    {
        string? code = PromptRequiredText("Enter the Project Code (E = back): ");
        if (code is null) return null;

        Console.Write($"Source table [Enter = {SQL_SOURCE_TABLE}]: ");
        string table = ReadLineOrFail().Trim();
        if (table.Length == 0) table = SQL_SOURCE_TABLE;

        if (!SafeTableName.IsMatch(table))
        {
            Console.WriteLine("[OUTPUT RESULT] That is not a valid table name (use e.g. dbo.MyTable).");
            return null;
        }

        try
        {
            var projects = await sqlReader.ListAvailableProjectsAsync(table);
            if (projects.Any(p => p.ProjectCode.Equals(code, StringComparison.OrdinalIgnoreCase)))
                return new InputSelection(code, table, null);

            Console.WriteLine($"[OUTPUT RESULT] Project '{code}' was not found in {table} ({projects.Count} project(s) there).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OUTPUT RESULT] Could not read {table}: {ex.Message}");
            Console.WriteLine("                The table needs the columns ProjectCode, CustomerCode and DataIds.");
        }
        return null;
    }

    // Option 3: customer + project label + pasted device IDs. The customer is checked against
    // the quota table now, because the pipeline cannot allocate clusters without its pattern.
    private static async Task<InputSelection?> ChooseManualDevicesAsync(string sqlConn)
    {
        string? customer = PromptRequiredText("Customer code, e.g. OILTEK (E = back): ", "Customer code");
        if (customer is null) return null;

        try
        {
            await QuotaCatalog.LoadQuotasFromDbAsync(sqlConn, SQL_QUOTA_TABLE, customer);
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine($"[OUTPUT RESULT] No quota pattern for customer '{customer}' in {SQL_QUOTA_TABLE}. " +
                              "Add one first, or use a customer that has one.");
            return null;
        }

        string? project = PromptRequiredText("Project code to save the results under (E = back): ");
        if (project is null) return null;

        Console.WriteLine("Paste or type device IDs - separate with spaces, commas or new lines.");
        Console.WriteLine("Finish with an empty line:");

        var ids = new List<string>();
        while (true)
        {
            string line = ReadLineOrFail().Trim();
            if (line.Length == 0)
            {
                if (ids.Count > 0) break;
                Console.WriteLine("[OUTPUT RESULT] Enter at least one device ID (or type E to go back).");
                continue;
            }
            if (line.Equals("E", StringComparison.OrdinalIgnoreCase) && ids.Count == 0) return null;

            ids.AddRange(line.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        }

        var distinct = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int dupes = ids.Count - distinct.Count;
        Console.WriteLine($"\n{distinct.Count} device ID(s) accepted" + (dupes > 0 ? $" ({dupes} duplicate(s) ignored)." : "."));
        Console.WriteLine("Note: results are saved to the output tables under this customer and project code.\n");

        return new InputSelection(project, SQL_SOURCE_TABLE, new DevicePredictRequest
        {
            project_code = project,
            customer_code = customer,
            data_ids = distinct
        });
    }

    private static void Compare(string projectCode, int assigned, int unknown, int unallocated)
    {
        if (!projectCode.Equals("A9998", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("  (no reference figures recorded for this project — nothing to compare)");
            return;
        }

        const int expAssigned = 90, expUnknown = 28, expUnallocated = 240;
        bool ok = assigned == expAssigned && unknown == expUnknown && unallocated == expUnallocated;

        Console.WriteLine("  Comparison with the subprocess run of the same project:");
        Row("Assigned", assigned, expAssigned);
        Row("Unknown", unknown, expUnknown);
        Row("Unallocated", unallocated, expUnallocated);
        Console.WriteLine();

        var prev = Console.ForegroundColor;
        Console.ForegroundColor = ok ? ConsoleColor.Green : ConsoleColor.Red;
        Console.WriteLine(ok
            ? "  MATCH — the HTTP service produces the same result as the subprocess."
            : "  MISMATCH — investigate before relying on the service.");
        Console.ForegroundColor = prev;

        static void Row(string label, int got, int expected) =>
            Console.WriteLine($"    {label,-14} got {got,4}   expected {expected,4}   " +
                              (got == expected ? "OK" : "DIFFERENT"));
    }

    private static async Task<bool> ServiceIsReachableAsync()
    {
        try
        {
            var resp = await Http.GetAsync("/ml-device-identifier");
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[!] Service responded {(int)resp.StatusCode} at /ml-device-identifier.");
                return false;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            bool loaded = doc.RootElement.TryGetProperty("pipeline_loaded", out var p) && p.GetBoolean();
            Console.WriteLine($"[Step 0/6] Service : reachable, models loaded = {loaded}\n");
            if (!loaded)
                Console.WriteLine("           (models not loaded — predictions will fail)");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[!] Service not reachable at {SERVICE_URL} — {ex.Message}");
            Console.WriteLine("    Start it with:");
            Console.WriteLine("      python -m uvicorn service:app --host 0.0.0.0 --port 8000");
            return false;
        }
    }

    // PostAsync<T> lived here and hand-rolled every call to the prediction
    // endpoints. HttpPredictionClient in Model.dll does that now, so both apps
    // share one implementation instead of keeping a second copy in this file.

    private static string GetConnectionString()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("SQL_CONN");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

        using var key = Registry.CurrentUser.OpenSubKey(REGISTRY_PATH);
        string? cs = key?.GetValue("connectionstring") as string;

        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException(
                $"'connectionstring' not found under HKEY_CURRENT_USER\\{REGISTRY_PATH}. " +
                "Set the SQL_CONN environment variable instead.");

        return cs;
    }
}

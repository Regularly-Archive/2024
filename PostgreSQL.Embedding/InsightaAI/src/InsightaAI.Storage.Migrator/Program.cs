using InsightaAI.Agent.Common;
using System.Text.Json;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Projects;
using Microsoft.Data.Sqlite;

return await StorageMigrationProgram.RunAsync(args);

internal static class StorageMigrationProgram
{
    private const string HelpText = """
        InsightaAI Storage Migrator - one-shot JSONL index -> insighta.db migration
        (session-storage-sqlite-design section 6.3)

        Usage:
          dotnet InsightaAI.Storage.Migrator.dll [--apply] [options]

        Modes:
          (default)        dry-run: compute and print the migration plan, write nothing
          --apply          apply the migration, then archive sources as .migrated
          --inspect        show current db and source file inventory, exit

        Options:
          --db <path>                insighta.db path (default: ~/.insighta/insighta.db)
          --sessions-jsonl <path>    sessions.jsonl source (default: ~/.insighta/sessions/sessions.jsonl)
          --projects-json <path>     projects.json source (default: ~/.insighta/projects.json)
          --help                     show this help

        Semantics:
          - sessions.jsonl rows: insert when missing; overwrite when strictly newer
            (equal updated_at -> skip, db wins, keeping reruns idempotent).
          - model_overrides is per-field on update: source non-null wins, source null
            keeps the db value (protects the P3->P4 backfill window).
          - projects.json entries follow the same strictly-newer rule; path_key
            collisions with a different id are skipped (db side kept).
          - corrupted rows are skipped and counted (better short than wrong).
          - on success (--apply) sources are renamed to *.migrated (never deleted;
            rollback = rename back). memories.db is not touched (decision D1-a).
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var options = MigrationOptions.Parse(args);
        if (options is null)
        {
            Console.WriteLine(HelpText);
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.WriteLine(HelpText);
            return 0;
        }

        if (options.Inspect)
        {
            return await InspectAsync(options);
        }

        Console.WriteLine($"Source sessions: {options.SessionsJsonlPath}");
        Console.WriteLine($"Source projects: {options.ProjectsJsonPath}");
        Console.WriteLine($"Destination:     {options.DatabasePath}");
        Console.WriteLine(options.Apply ? "Mode: apply (write + archive)" : "Mode: dry-run (no data will be written)");
        Console.WriteLine();

        await using var db = new InsightaDbContext(options.DatabasePath);
        var report = new MigrationReport();

        await MigrateSessionsAsync(db.SessionStore, options, report, options.Apply);
        await MigrateProjectsAsync(db.ProjectStore, options, report, options.Apply);

        Console.WriteLine();
        Console.WriteLine(
            $"Sessions: {report.SessionsInserted} inserted, {report.SessionsUpdated} updated, " +
            $"{report.SessionsSkipped} skipped, {report.SessionsCorrupt} corrupt");
        Console.WriteLine(
            $"Projects: {report.ProjectsInserted} inserted, {report.ProjectsUpdated} updated, " +
            $"{report.ProjectsSkipped} skipped" +
            (report.ProjectsSourceCorrupt ? " (source corrupt, NOT archived)" : string.Empty));

        foreach (var archived in report.ArchivedFiles)
        {
            Console.WriteLine($"Archived: {archived}");
        }

        foreach (var note in report.Notes)
        {
            Console.WriteLine($"Note:     {note}");
        }

        foreach (var error in report.Errors)
        {
            Console.Error.WriteLine($"  - {error}");
        }

        if (!options.Apply && report.Errors.Count == 0)
        {
            Console.WriteLine("Dry-run complete. Re-run with --apply to write.");
        }

        return report.Errors.Count == 0 ? 0 : 1;
    }

    private static async Task<int> InspectAsync(MigrationOptions options)
    {
        Console.WriteLine($"insighta.db:      {(File.Exists(options.DatabasePath) ? FileSize(options.DatabasePath) : "missing")}");
        Console.WriteLine($"sessions.jsonl:   {(File.Exists(options.SessionsJsonlPath) ? FileSize(options.SessionsJsonlPath) : "missing")}");
        Console.WriteLine($"projects.json:    {(File.Exists(options.ProjectsJsonPath) ? FileSize(options.ProjectsJsonPath) : "missing")}");

        if (File.Exists(options.DatabasePath))
        {
            await using var db = new InsightaDbContext(options.DatabasePath);
            var sessions = await db.SessionStore.GetSessionsAsync(limit: int.MaxValue);
            var projects = await db.ProjectStore.ListAsync();
            Console.WriteLine($"db sessions (main): {sessions.Count}");
            Console.WriteLine($"db projects:        {projects.Count}");
        }

        foreach (var legacy in new[] { options.SessionsJsonlPath, options.ProjectsJsonPath })
        {
            if (File.Exists(legacy + ".migrated"))
            {
                Console.WriteLine($"archived present: {legacy}.migrated");
            }
        }

        return 0;
    }

    private static async Task MigrateSessionsAsync(
        SqliteSessionStore sessionStore,
        MigrationOptions options,
        MigrationReport report,
        bool apply)
    {
        if (!File.Exists(options.SessionsJsonlPath))
        {
            report.Notes.Add("sessions.jsonl missing (already migrated or fresh install); sessions skipped");
            return;
        }

        foreach (var line in File.ReadAllLines(options.SessionsJsonlPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            SessionRecord? source;
            try
            {
                source = JsonSerializer.Deserialize<SessionRecord>(line, StorageJson.Options);
            }
            catch (JsonException)
            {
                source = null;
            }

            if (source is null || string.IsNullOrWhiteSpace(source.Id) || string.IsNullOrWhiteSpace(source.Model))
            {
                report.SessionsCorrupt++;
                continue;
            }

            var existing = await sessionStore.GetSessionAsync(source.Id);
            if (existing is null)
            {
                if (apply)
                {
                    await sessionStore.ImportAsync(source);
                }
                report.SessionsInserted++;
                continue;
            }

            // Strictly newer wins; equal -> skip (db wins). Keeps reruns idempotent.
            if (source.UpdatedAt > existing.UpdatedAt)
            {
                // model_overrides per-field: source non-null wins, source null keeps db value.
                source.ModelOverrides ??= existing.ModelOverrides;
                if (apply)
                {
                    await sessionStore.ImportAsync(source);
                }
                report.SessionsUpdated++;
            }
            else
            {
                report.SessionsSkipped++;
            }
        }

        if (apply)
        {
            Archive(options.SessionsJsonlPath, report);
        }
    }

    private static async Task MigrateProjectsAsync(
        SqliteProjectStore projectStore,
        MigrationOptions options,
        MigrationReport report,
        bool apply)
    {
        if (!File.Exists(options.ProjectsJsonPath))
        {
            report.Notes.Add("projects.json missing (already migrated or fresh install); projects skipped");
            return;
        }

        ProjectsFile? doc;
        try
        {
            doc = JsonSerializer.Deserialize<ProjectsFile>(
                await File.ReadAllTextAsync(options.ProjectsJsonPath), StorageJson.Options);
        }
        catch (JsonException)
        {
            // Corrupted source is NOT archived (still has salvage value), only reported.
            report.ProjectsSourceCorrupt = true;
            report.Errors.Add($"projects.json is not valid JSON; nothing migrated, file left in place");
            return;
        }

        if (doc is null)
        {
            report.ProjectsSourceCorrupt = true;
            return;
        }

        foreach (var source in doc.Projects)
        {
            if (string.IsNullOrWhiteSpace(source.Id) || string.IsNullOrWhiteSpace(source.Path))
            {
                report.ProjectsSkipped++;
                continue;
            }

            var existing = await projectStore.ResolveAsync(source.Id);
            var newer = existing is null || source.UpdatedAt > existing.UpdatedAt;
            if (!newer)
            {
                report.ProjectsSkipped++;
                continue;
            }

            if (apply)
            {
                try
                {
                    await projectStore.ImportAsync(source);
                }
                catch (SqliteException)
                {
                    // path_key collides with a different id - keep db side, skip source.
                    report.ProjectsSkipped++;
                    report.Errors.Add($"project {source.Id} path collides with another project: {source.Path}");
                    continue;
                }
            }

            if (existing is null)
            {
                report.ProjectsInserted++;
            }
            else
            {
                report.ProjectsUpdated++;
            }
        }

        if (apply && !report.ProjectsSourceCorrupt)
        {
            Archive(options.ProjectsJsonPath, report);
        }
    }

    private static void Archive(string path, MigrationReport report)
    {
        var archivePath = path + ".migrated";
        File.Move(path, archivePath, overwrite: true);
        report.ArchivedFiles.Add(archivePath);
    }

    private static string FileSize(string path) =>
        $"{new FileInfo(path).Length:N0} bytes";

    private sealed class InsightaDbContext : IDisposable, IAsyncDisposable
    {
        public InsightaDbContext(string databasePath)
        {
            SessionStore = new SqliteSessionStore(databasePath);
            ProjectStore = new SqliteProjectStore(databasePath);
        }

        public SqliteSessionStore SessionStore { get; }

        public SqliteProjectStore ProjectStore { get; }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MigrationOptions
    {
        public bool ShowHelp { get; private set; }

        public bool Inspect { get; private set; }

        public bool Apply { get; private set; }

        public string DatabasePath { get; private set; } = DefaultInsightaDb();

        public string SessionsJsonlPath { get; private set; } =
            Path.Combine(DefaultSessionsRoot(), "sessions.jsonl");

        public string ProjectsJsonPath { get; private set; } = DefaultProjectsJson();

        public static string DefaultInsightaDb() => Path.Combine(InsightaRoot(), "insighta.db");

        public static string DefaultSessionsRoot() => Path.Combine(InsightaRoot(), "sessions");

        public static string DefaultProjectsJson() => Path.Combine(InsightaRoot(), "projects.json");

        private static string InsightaRoot() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".insighta");

        public static MigrationOptions? Parse(string[] args)
        {
            var options = new MigrationOptions();
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--help":
                    case "-h":
                        options.ShowHelp = true;
                        break;
                    case "--inspect":
                        options.Inspect = true;
                        break;
                    case "--apply":
                        options.Apply = true;
                        break;
                    case "--db":
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }
                        options.DatabasePath = args[++i];
                        break;
                    case "--sessions-jsonl":
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }
                        options.SessionsJsonlPath = args[++i];
                        break;
                    case "--projects-json":
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }
                        options.ProjectsJsonPath = args[++i];
                        break;
                    default:
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        return null;
                }
            }

            return options;
        }
    }

    private sealed class MigrationReport
    {
        public int SessionsInserted { get; set; }

        public int SessionsUpdated { get; set; }

        public int SessionsSkipped { get; set; }

        public int SessionsCorrupt { get; set; }

        public int ProjectsInserted { get; set; }

        public int ProjectsUpdated { get; set; }

        public int ProjectsSkipped { get; set; }

        public bool ProjectsSourceCorrupt { get; set; }

        public List<string> ArchivedFiles { get; } = [];

        public List<string> Notes { get; } = [];

        public List<string> Errors { get; } = [];
    }
}


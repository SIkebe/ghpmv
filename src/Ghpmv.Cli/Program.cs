using System.CommandLine;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Ghpmv.Cli;
using Ghpmv.Core;
using Ghpmv.Core.Browser;
using Ghpmv.Core.Export;
using Ghpmv.Core.Fixtures;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;
using Ghpmv.Core.Verify;
using Microsoft.Playwright;

var rootCommand = new RootCommand("ghpmv — GitHub Projects Migrator (org-to-org, including Views and Workflows).");

// export
var orgOption = new Option<string>("--org")
{
    Description = "Source organization login (or user login with --owner-type user).",
    Required = true,
};
var projectOption = new Option<int?>("--project")
{
    Description = "Project number in the source organization. When omitted, all projects of the owner are exported to <out>/<number>/ (closed projects excluded unless --include-closed).",
};
var ownerTypeOption = new Option<string>("--owner-type")
{
    Description = "Owner type of the project(s): organization or user.",
    DefaultValueFactory = _ => "organization",
};
ownerTypeOption.Validators.Add(result =>
{
    var value = result.GetValueOrDefault<string>();
    if (!string.Equals(value, "organization", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(value, "user", StringComparison.OrdinalIgnoreCase))
    {
        result.AddError("--owner-type must be one of: organization, user.");
    }
});
var includeClosedOption = new Option<bool>("--include-closed")
{
    Description = "Also export closed projects when --project is omitted.",
};
var apiBaseUrlOption = new Option<string?>("--base-url")
{
    Description = "GraphQL API base URL of the source, e.g. https://api.TENANT.ghe.com or https://api.TENANT.ghe.com/graphql (GHEC with data residency; untested). Defaults to https://api.github.com/graphql.",
};
apiBaseUrlOption.Validators.Add(ValidateBaseUrl);
var targetBaseUrlOption = new Option<string?>("--target-base-url")
{
    Description = "GraphQL API base URL of the target, e.g. https://api.TENANT.ghe.com or https://api.TENANT.ghe.com/graphql (GHEC with data residency; untested). Defaults to https://api.github.com/graphql.",
};
targetBaseUrlOption.Validators.Add(ValidateBaseUrl);
var outOption = new Option<string>("--out")
{
    Description = "Output directory for the snapshot.",
    DefaultValueFactory = _ => "./ghpmv-export",
};
var tokenOption = new Option<string?>("--token")
{
    Description = "GitHub token. Defaults to the GITHUB_TOKEN, then GHPMV_TOKEN environment variable.",
};
var enableBrowserOption = new Option<bool>("--enable-browser-automation")
{
    Description = "Also read or write UI-only project settings with browser automation (requires 'ghpmv setup --browsers' and 'ghpmv login').",
};
var browserProfileOption = new Option<string?>("--browser-profile")
{
    Description = "Named browser profile from 'ghpmv login --profile <name>'. Use different profiles for source and target when they use different accounts (e.g. non-EMU source, EMU target).",
};
var browserBaseUrlOption = new Option<string?>("--browser-base-url")
{
    Description = "GitHub web base URL for browser automation. Derived from the API URL when omitted, e.g. https://TENANT.ghe.com for https://api.TENANT.ghe.com.",
};
browserBaseUrlOption.Validators.Add(ValidateBrowserBaseUrl);
var noUpdateCheckOption = new Option<bool>("--no-update-check")
{
    Description = "Skip the update check against GitHub Releases (also disabled by the GHPMV_NO_UPDATE_CHECK environment variable).",
};
var allowSensitiveDiagnosticsOption = new Option<bool>("--allow-sensitive-diagnostics")
{
    Description = "For this invocation only, save failed API response bodies to a unique ghpmv-sensitive-api-<id>.jsonl in the current directory (created only on failure). Sensitive; review before sharing. Ordinary API errors stay sanitized.",
};
var noHtmlReportOption = new Option<bool>("--no-html-report")
{
    Description = "Do not write HTML reports automatically beside import failure logs or the verify --report-json file.",
};

var exportCommand = new Command("export", "Export one project (or all projects of an owner) from the source to JSON snapshots.")
{
    orgOption,
    projectOption,
    ownerTypeOption,
    includeClosedOption,
    outOption,
    tokenOption,
    apiBaseUrlOption,
    enableBrowserOption,
    browserProfileOption,
    browserBaseUrlOption,
    noUpdateCheckOption,
    allowSensitiveDiagnosticsOption,
};

exportCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var apiDiagnostics = new ApiDiagnosticSession();
    using var sensitiveDiagnostics = parseResult.GetValue(allowSensitiveDiagnosticsOption)
        ? new SensitiveApiDiagnostics(Environment.CurrentDirectory, Console.Error.WriteLine, apiDiagnostics)
        : null;
    var org = parseResult.GetValue(orgOption)!;
    var projectNumber = parseResult.GetValue(projectOption);
    var ownerType = ParseOwnerType(parseResult.GetValue(ownerTypeOption)!);
    var includeClosed = parseResult.GetValue(includeClosedOption);
    var outDirectory = parseResult.GetValue(outOption)!;
    var baseUrl = parseResult.GetValue(apiBaseUrlOption);
    var updateCheck = StartUpdateCheck(parseResult.GetValue(noUpdateCheckOption));
    var enableBrowserAutomation = parseResult.GetValue(enableBrowserOption);
    var token = parseResult.GetValue(tokenOption)
        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
        ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN");

    if (string.IsNullOrWhiteSpace(token))
    {
        Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN.");
        return 1;
    }

    var graphQlBaseUrl = baseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(baseUrl);
    using var client = new GitHubGraphQLClient(token, graphQlBaseUrl) { DiagnosticSession = apiDiagnostics };
    client.OnRetry = Console.Error.WriteLine;
    var exporter = new ProjectExporter(client) { OnProgress = Console.Error.WriteLine, OwnerType = ownerType };

    BrowserSession? session = null;
    try
    {
        ViewUiExporter? uiExporter = null;
        WorkflowUiExporter? workflowExporter = null;
        CollaboratorUiExporter? collaboratorExporter = null;
        FieldDefaultUiExporter? fieldDefaultExporter = null;
        if (enableBrowserAutomation)
        {
            session = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(graphQlBaseUrl, parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(browserProfileOption),
            });
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await session.ValidateAuthenticationAsync(apiLogin, cancellationToken);
            uiExporter = new ViewUiExporter(session) { OnProgress = Console.Error.WriteLine };
            workflowExporter = new WorkflowUiExporter(session) { OnProgress = Console.Error.WriteLine };
            collaboratorExporter = new CollaboratorUiExporter(session) { OnProgress = Console.Error.WriteLine };
            fieldDefaultExporter = new FieldDefaultUiExporter(session) { OnProgress = Console.Error.WriteLine };
        }

        // Installs the browser enrichment hook for one project number.
        void SetBrowserHook(int number)
        {
            if (uiExporter is null
                || workflowExporter is null
                || collaboratorExporter is null
                || fieldDefaultExporter is null)
            {
                return;
            }

            exporter.PostExportAsync = async (snapshot, ct) =>
            {
                snapshot = await fieldDefaultExporter.EnrichAsync(snapshot, org, ownerType, number, ct);
                snapshot = await uiExporter.EnrichAsync(snapshot, org, ownerType, number, ct);
                snapshot = await workflowExporter.EnrichAsync(snapshot, org, ownerType, number, ct);
                return await collaboratorExporter.EnrichAsync(snapshot, org, ownerType, number, ct);
            };
        }

        var snapshots = new List<ProjectSnapshot>();
        if (projectNumber is { } singleNumber)
        {
            SetBrowserHook(singleNumber);
            var snapshot = await exporter.ExportAsync(org, singleNumber, cancellationToken);
            var path = await SnapshotFile.SaveAsync(snapshot, outDirectory, cancellationToken);
            Console.Error.WriteLine($"Snapshot written to {path}");
            snapshots.Add(snapshot);
        }
        else
        {
            var entries = await exporter.ListProjectsAsync(org, includeClosed, cancellationToken);
            if (entries.Count == 0)
            {
                Console.Error.WriteLine($"No projects found for {parseResult.GetValue(ownerTypeOption)} '{org}'.");
                await NotifyUpdateAsync(updateCheck);
                return 0;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"({i + 1}/{entries.Count}) Exporting project #{entry.Number} '{entry.Title}'..."));
                SetBrowserHook(entry.Number);
                var snapshot = await exporter.ExportAsync(org, entry.Number, cancellationToken);
                var directory = Path.Combine(outDirectory, entry.Number.ToString(CultureInfo.InvariantCulture));
                var path = await SnapshotFile.SaveAsync(snapshot, directory, cancellationToken);
                Console.Error.WriteLine($"Snapshot written to {path}");
                snapshots.Add(snapshot);
            }
        }

        foreach (var warning in (fieldDefaultExporter?.Warnings ?? [])
            .Concat(uiExporter?.Warnings ?? [])
            .Concat(workflowExporter?.Warnings ?? [])
            .Concat(collaboratorExporter?.Warnings ?? []))
        {
            Console.Error.WriteLine($"warning: {warning}");
        }

        await MappingTemplates.WriteAsync(snapshots, outDirectory, Console.Error.WriteLine, cancellationToken);
        await NotifyUpdateAsync(updateCheck);
        return 0;
    }
    catch (Exception exception) when (exception is GitHubGraphQLException or InvalidOperationException or IOException or UnauthorizedAccessException or PlaywrightException or TimeoutException or ArgumentException or FormatException or JsonException or KeyNotFoundException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
    finally
    {
        if (session is not null)
        {
            await session.DisposeAsync();
        }
    }
});

rootCommand.Subcommands.Add(exportCommand);

// import
var importOrgOption = new Option<string>("--org")
{
    Description = "Target organization login (or user login with --owner-type user).",
    Required = true,
};
var inOption = new Option<string>("--in")
{
    Description = "Directory containing the snapshot.",
    DefaultValueFactory = _ => "./ghpmv-export",
};
var projectNumberOption = new Option<int?>("--project-number")
{
    Description = "Import into this existing project number instead of searching by title or creating a new project (mutually exclusive with --on-conflict and --project-title).",
};
var projectTitleOption = new Option<string?>("--project-title")
{
    Description = "Override the snapshot's project title (mutually exclusive with --project-number).",
};
var onConflictOption = new Option<string>("--on-conflict")
{
    Description = "What to do when a project with the same title already exists: skip, update or fail.",
    DefaultValueFactory = _ => "fail",
};
onConflictOption.Validators.Add(result =>
{
    if (!ConflictActions.TryParse(result.GetValueOrDefault<string>(), out _))
    {
        result.AddError("--on-conflict must be one of: skip, update, fail.");
    }
});
var repoMappingOption = new Option<string?>("--repo-mapping")
{
    Description = "CSV file mapping source repositories to target repositories (header: source,target; rows: org/repo,org/repo).",
};
var confirmDeletePendingProjectOption = new Option<string?>("--confirm-delete-pending-project")
{
    Description = "Authorize deletion of this exact pending Project node ID after verifying it on the target GitHub host. Resume state alone never authorizes deletion.",
};
confirmDeletePendingProjectOption.Validators.Add(result =>
{
    if (string.IsNullOrWhiteSpace(result.GetValueOrDefault<string>()))
    {
        result.AddError("--confirm-delete-pending-project requires a nonempty Project node ID.");
    }
});
var userMappingOption = new Option<string?>("--user-mapping")
{
    Description = "CSV file mapping source user logins to target logins (header: mannequin-user,mannequin-id,target-user; mannequin-id is ignored).",
};
var organizationMappingOption = new Option<string?>("--org-mapping")
{
    Description = "CSV file mapping source organizations to target organizations (header: source,target). Repository owner mappings are inferred when unambiguous.",
};
var teamMappingOption = new Option<string?>("--team-mapping")
{
    Description = "CSV file mapping linked Teams (header: source,target; rows: organization/slug,organization/slug). Unmapped Teams keep their slug in the target organization.",
};

var importCommand = new Command("import", "Import a JSON snapshot into the target organization or user.")
{
    importOrgOption,
    ownerTypeOption,
    inOption,
    projectNumberOption,
    projectTitleOption,
    onConflictOption,
    confirmDeletePendingProjectOption,
    repoMappingOption,
    userMappingOption,
    organizationMappingOption,
    teamMappingOption,
    tokenOption,
    targetBaseUrlOption,
    enableBrowserOption,
    browserProfileOption,
    browserBaseUrlOption,
    noUpdateCheckOption,
    allowSensitiveDiagnosticsOption,
    noHtmlReportOption,
};

importCommand.Validators.Add(result =>
{
    if (result.GetResult(projectNumberOption) is null)
    {
        return;
    }

    if (result.GetResult(onConflictOption) is { Implicit: false })
    {
        result.AddError("--project-number cannot be combined with --on-conflict (the existing project is always updated).");
    }

    if (result.GetResult(projectTitleOption) is not null)
    {
        result.AddError("--project-number cannot be combined with --project-title (the existing project keeps its title).");
    }
});

importCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var apiDiagnostics = new ApiDiagnosticSession();
    using var sensitiveDiagnostics = parseResult.GetValue(allowSensitiveDiagnosticsOption)
        ? new SensitiveApiDiagnostics(Environment.CurrentDirectory, Console.Error.WriteLine, apiDiagnostics)
        : null;
    var org = parseResult.GetValue(importOrgOption)!;
    var ownerType = ParseOwnerType(parseResult.GetValue(ownerTypeOption)!);
    var inDirectory = parseResult.GetValue(inOption)!;
    var projectNumber = parseResult.GetValue(projectNumberOption);
    var projectTitle = parseResult.GetValue(projectTitleOption);
    var baseUrl = parseResult.GetValue(targetBaseUrlOption);
    var updateCheck = StartUpdateCheck(parseResult.GetValue(noUpdateCheckOption));
    var enableBrowserAutomation = parseResult.GetValue(enableBrowserOption);
    IDisposable operationLease;
    try
    {
        operationLease = ResumeStateStore.AcquireOperationLease(inDirectory);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
    using var resumeOperationLease = operationLease;
    using var diagnostics = new ImportFailureDiagnostics(
        org,
        ownerType.ToString().ToLowerInvariant(),
        projectNumber,
        enableBrowserAutomation,
        apiDiagnostics)
    {
        WriteHtmlReports = !parseResult.GetValue(noHtmlReportOption),
    };
    if (!ConflictActions.TryParse(parseResult.GetValue(onConflictOption), out var onConflict))
    {
        return await diagnostics.ReportEarlyFailureAsync(inDirectory,
            new ArgumentException("--on-conflict must be one of: skip, update, fail."));
    }

    var token = parseResult.GetValue(tokenOption)
        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
        ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN");

    if (string.IsNullOrWhiteSpace(token))
    {
        return await diagnostics.ReportEarlyFailureAsync(inDirectory,
            new InvalidOperationException("no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN."));
    }

    Uri? graphQlBaseUrl;
    try
    {
        graphQlBaseUrl = baseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(baseUrl);
    }
    catch (Exception exception) when (exception is ArgumentException or FormatException)
    {
        return await diagnostics.ReportEarlyFailureAsync(inDirectory,
            new ArgumentException("The target API base URL is invalid."));
    }
    using var client = new GitHubGraphQLClient(token, graphQlBaseUrl) { DiagnosticSession = apiDiagnostics };
    using var rest = new GitHubRestClient(
        token,
        graphQlBaseUrl is null ? null : GitHubRestClient.ToRestBaseUri(graphQlBaseUrl))
    {
        DiagnosticSession = apiDiagnostics,
    };
    client.OnRetry = diagnostics.WriteProgress;
    rest.OnRetry = diagnostics.WriteProgress;
    BrowserSession? session = null;
    ProjectTemplateWriteSession? templateWriteSession = null;
    Exception? importFailure = null;

    var exitCode = 1;
    try
    {
        exitCode = await RunImportAsync();
    }
    finally
    {
        importFailure = await new ImportFailureFinalizer(diagnostics, inDirectory).CompleteAsync(
            importFailure,
            templateWriteSession is { RestorationRequired: true }
                ? () => templateWriteSession.RestoreAsync(CancellationToken.None)
                : null,
            session is null
                ? null
                : () => session.DisposeAsync(),
            sensitiveDiagnostics is null ? null : sensitiveDiagnostics.Dispose);
    }
    return importFailure is null ? exitCode : 1;

    async Task<int> RunImportAsync()
    {
        try
        {
            diagnostics.SetStage("loading-snapshot");
            var snapshot = await SnapshotFile.LoadAsync(inDirectory, cancellationToken);
            diagnostics.SetSnapshot(snapshot, projectTitle);

            diagnostics.SetStage("preflight");
            var repoMappingPath = parseResult.GetValue(repoMappingOption);
            var userMappingPath = parseResult.GetValue(userMappingOption);
            var repoMapping = repoMappingPath is null
                ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
                : CsvMapping.Load(repoMappingPath);
            var userMapping = userMappingPath is null
                ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
                : CsvMapping.LoadUserMapping(userMappingPath);
            var organizationMappingPath = parseResult.GetValue(organizationMappingOption);
            var organizationMapping = organizationMappingPath is null
                ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
                : CsvMapping.Load(organizationMappingPath);
            var teamMappingPath = parseResult.GetValue(teamMappingOption);
            var teamMapping = teamMappingPath is null
                ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
                : CsvMapping.Load(teamMappingPath);

            if (projectTitle is not null)
            {
                snapshot = snapshot with
                {
                    Source = MigrationDiagnostics.Source(snapshot),
                    Project = snapshot.Project with { Title = projectTitle },
                };
            }

            if (ownerType == ProjectOwnerType.User && snapshot.Project.Template is true)
            {
                throw new InvalidOperationException(
                    "A user-owned Project cannot be marked as a template. Import this snapshot into an organization-owned Project.");
            }

            var capabilityPlan = ImportCapabilityAnalyzer.Analyze(snapshot, enableBrowserAutomation, ownerType);
            if (ownerType == ProjectOwnerType.User && capabilityPlan.RequiresOrganizationAdministrator)
            {
                throw new InvalidOperationException(
                    "Snapshots containing organization Issue Fields cannot be imported into a user-owned Project.");
            }

            async Task ValidateBrowserBeforeWriteAsync(CancellationToken ct)
            {
                var filterTransforms = ProjectFilterTransformer.AnalyzeSnapshot(
                    snapshot,
                    userMapping,
                    repoMapping,
                    organizationMapping);
                foreach (var transform in filterTransforms)
                {
                    diagnostics.WriteProgress(
                        $"Filter preflight {transform.Location}: '{transform.Result.Original}' -> '{transform.Result.Transformed}'");

                    foreach (var identifier in transform.Result.Unresolved)
                    {
                        diagnostics.WriteProgress(
                            $"warning: Filter preflight {transform.Location}: unmapped {identifier.Qualifier} value '{identifier.Value}'");
                    }

                    foreach (var identifier in transform.Result.Unchanged)
                    {
                        diagnostics.WriteProgress(
                            $"Filter preflight {transform.Location}: mapping not required for {identifier.Qualifier} value '{identifier.Value}'");
                    }

                    foreach (var identifier in transform.Result.Unsupported)
                    {
                        diagnostics.WriteProgress(
                            $"warning: Filter preflight {transform.Location}: unsupported qualifier '{identifier.Qualifier}' was left unchanged");
                    }
                }

                var repositoryResolutions = ProjectFilterTransformer.AnalyzeAutoAddRepositories(snapshot, repoMapping);
                foreach (var repository in repositoryResolutions.Where(result =>
                             result.Resolution.Status != RepositoryResolutionStatus.Mapped))
                {
                    diagnostics.WriteProgress(
                        $"warning: Filter preflight {repository.Location}: {repository.Resolution.Status.ToString().ToLowerInvariant()} Auto-add repository '{repository.Resolution.Source}'");
                }

                if (filterTransforms.Any(transform => transform.Result.Unresolved.Count > 0)
                    || repositoryResolutions.Any(result => result.Resolution.Status != RepositoryResolutionStatus.Mapped))
                {
                    throw new InvalidOperationException(
                        "Filter mapping preflight failed; fill the generated mapping CSV rows before importing.");
                }

                session = new BrowserSession(new BrowserSessionOptions
                {
                    BaseUrl = BrowserBaseUrl.Resolve(graphQlBaseUrl, parseResult.GetValue(browserBaseUrlOption)),
                    Profile = parseResult.GetValue(browserProfileOption),
                });
                var apiLogin = await client.GetViewerLoginAsync(ct);
                await session.ValidateAuthenticationAsync(apiLogin, ct);
            }

            var importPreflightCompleted = false;
            async Task ValidateImportBeforeWriteAsync(CancellationToken ct)
            {
                if (importPreflightCompleted)
                {
                    return;
                }

                diagnostics.SetStage("preflight");
                if (enableBrowserAutomation)
                {
                    ViewUiImporter.ValidateSharedRoadmapDisplaySettings(snapshot.Views);
                }

                await ImportCapabilityPreflight.ValidateAsync(
                    ownerType == ProjectOwnerType.Organization
                        ? capabilityPlan
                        : capabilityPlan with { RequiresOrganizationAdministrator = false },
                    org,
                    repoMapping,
                    rest,
                    ct);
                if (enableBrowserAutomation)
                {
                    await ValidateBrowserBeforeWriteAsync(ct);
                }

                importPreflightCompleted = true;
                diagnostics.SetStage("importing-project");
            }

            var itemLog = await ImportLog.LoadAsync(inDirectory, cancellationToken);
            var projectLog = await ProjectImportLog.LoadAsync(inDirectory, cancellationToken);
            async Task PersistUnresolvedWarningsAsync(
                int projectWarningCount,
                int itemWarningCount,
                int viewWarningCount,
                int workflowWarningCount)
            {
                if (projectWarningCount == 0
                    && itemWarningCount == 0
                    && (!enableBrowserAutomation || (viewWarningCount == 0 && workflowWarningCount == 0)))
                {
                    return;
                }

                var warningLog = await ProjectImportLog.LoadAsync(inDirectory, CancellationToken.None);
                var previousWarningState = warningLog.HasUnresolvedWarnings;
                warningLog.TryMarkImportCompleted(
                    enableBrowserAutomation,
                    projectWarningCount,
                    itemWarningCount,
                    viewWarningCount,
                    workflowWarningCount);
                if (warningLog.HasUnresolvedWarnings != previousWarningState)
                {
                    await warningLog.SaveAsync(inDirectory, CancellationToken.None);
                }
            }

            ImportLog? templateLog = itemLog;
            async Task PersistTemplateRestorationAsync(bool required, CancellationToken ct)
            {
                var latestLog = await ImportLog.LoadAsync(inDirectory, ct)
                    ?? templateLog
                    ?? throw new InvalidOperationException(
                        $"{ImportLog.FileName} was unavailable while persisting template restoration state.");
                latestLog.TemplateRestorationRequired = required;
                await latestLog.SaveAsync(inDirectory, ct);
                templateLog = latestLog;
            }

            if (itemLog is { TemplateRestorationRequired: true })
            {
                templateWriteSession = await ProjectTemplateWriteSession.PrepareAsync(
                    client,
                    itemLog.ProjectId,
                    restorationWasPending: true,
                    PersistTemplateRestorationAsync,
                    diagnostics.WriteProgress,
                    cancellationToken);
            }

            if (itemLog is not null
                && !string.Equals(
                    itemLog.SourceSnapshotFingerprint,
                    ImportLog.ComputeSnapshotFingerprint(snapshot),
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{ImportLog.FileName} in '{inDirectory}' belongs to a different source snapshot.");
            }

            var hasIncompleteItemWork = itemLog is { PendingDrafts.Count: > 0 }
                || itemLog is { PendingContents.Count: > 0 }
                || itemLog is { HasIncompleteItems: true };
            var hasIncompleteStatusUpdateWork = itemLog is not null
                && snapshot.StatusUpdates is { } capturedStatusUpdates
                && (itemLog.PendingStatusUpdates.Count > 0
                    || itemLog.StatusUpdates.Count < capturedStatusUpdates.Count
                    || itemLog.TemplateRestorationRequired);
            var hasIncompleteProjectWork = projectLog.PendingProject is not null
                || projectLog.PendingFields.Count > 0
                || projectLog.PendingIssueFields.Count > 0
                || projectLog.PendingIssueFieldLinks.Count > 0
                || projectLog.PendingViews.Count > 0
                || (projectLog.CreatedProjectId is not null && projectLog.ImportCompleted is false);
            var pendingItemProjectId = itemLog?.ProjectId;
            var importer = new ProjectImporter(client)
            {
                OnConflict = hasIncompleteItemWork || hasIncompleteStatusUpdateWork || hasIncompleteProjectWork
                    ? ConflictAction.Update
                    : onConflict,
                OwnerType = ownerType,
                RepositoryMapping = repoMapping,
                UserMapping = userMapping,
                OrganizationMapping = organizationMapping,
                TeamMapping = teamMapping,
                BrowserViewEnrichmentPlanned = enableBrowserAutomation,
                BrowserFieldDefaultEnrichmentPlanned = enableBrowserAutomation,
                OnProgress = diagnostics.WriteProgress,
                OnTargetProjectResolved = diagnostics.SetTargetProject,
                OnTargetIdentityResolved = diagnostics.SetTargetIdentity,
                BeforeWriteAsync = ValidateImportBeforeWriteAsync,
                OperationLogDirectory = inDirectory,
                PendingItemProjectId = pendingItemProjectId,
                ConfirmedPendingProjectDeletionId = parseResult.GetValue(confirmDeletePendingProjectOption),
            };

            diagnostics.SetStage("importing-project");
            var result = projectNumber is { } number
                ? await importer.ImportIntoAsync(snapshot, org, number, cancellationToken)
                : await importer.ImportAsync(snapshot, org, cancellationToken);
            diagnostics.SetTargetProject(result.ProjectNumber, result.Url);
            await PersistUnresolvedWarningsAsync(
                importer.Warnings.Count,
                itemWarningCount: 0,
                viewWarningCount: result.ViewWarningCount,
                workflowWarningCount: 0);

            if (result.Outcome == ProjectImportOutcome.Skipped)
            {
                diagnostics.WriteProgress("Project already exists; skipped without making changes.");
                Console.WriteLine(result.Url);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"result={FormatProjectImportOutcome(result.Outcome)} project={result.ProjectNumber}"));
                await NotifyUpdateAsync(updateCheck);
                return 0;
            }

            var fieldDefaultWarnings = 0;
            string? fieldDefaultSummary = null;
            diagnostics.SetStage("importing-items");
            var itemImporter = new ItemImporter(client)
            {
                RepositoryMapping = repoMapping,
                UserMapping = userMapping,
                OnProgress = diagnostics.WriteProgress,
                ReapplyCompletedFieldValues = result.Outcome == ProjectImportOutcome.Updated,
            };
            ItemImportResult itemResult;
            if (enableBrowserAutomation)
            {
                System.Diagnostics.Debug.Assert(session is not null);
                var sequence = await FieldDefaultUiImporter.RunImportSequenceAsync(
                    snapshot,
                    async (phase, desiredSnapshot, ct) =>
                    {
                        var defaultImporter = new FieldDefaultUiImporter(session)
                        {
                            OnProgress = diagnostics.WriteProgress,
                        };
                        await defaultImporter.ImportAsync(
                            desiredSnapshot,
                            org,
                            ownerType,
                            result.ProjectNumber,
                            ct);
                        if (phase == FieldDefaultUiImporter.FieldDefaultImportPhase.ApplyAfterItems)
                        {
                            foreach (var warning in defaultImporter.Warnings)
                            {
                                diagnostics.WriteProgress($"warning: {warning}");
                            }
                        }

                        return new FieldDefaultUiImporter.FieldDefaultImportStepResult
                        {
                            AppliedCount = defaultImporter.AppliedCount,
                            Warnings = defaultImporter.Warnings,
                        };
                    },
                    ct => itemImporter.ImportAsync(snapshot, result, inDirectory, ct),
                    candidate => candidate.Skipped,
                    cancellationToken);
                itemResult = sequence.ItemResult;
                fieldDefaultWarnings = sequence.Warnings.Count;
                fieldDefaultSummary = sequence.Summary;
                if (sequence.DefaultsDeferred)
                {
                    diagnostics.WriteProgress($"warning: {sequence.Warnings[0]}");
                }
            }
            else
            {
                itemResult = await itemImporter.ImportAsync(snapshot, result, inDirectory, cancellationToken);
            }

            await PersistUnresolvedWarningsAsync(
                importer.Warnings.Count,
                itemResult.Warnings.Count,
                viewWarningCount: result.ViewWarningCount,
                workflowWarningCount: 0);
            var statusUpdateResult = new StatusUpdateImportResult
            {
                Created = 0,
                Resumed = 0,
                AlreadyComplete = 0,
            };
            if (snapshot.StatusUpdates is { Count: > 0 })
            {
                diagnostics.SetStage("importing-status-updates");
                templateLog = await ImportLog.LoadAsync(inDirectory, cancellationToken)
                    ?? new ImportLog
                    {
                        ProjectId = result.ProjectId,
                        SourceSnapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot),
                    };
                if (ProjectTemplateWriteSession.RequiresPreparation(templateWriteSession))
                {
                    templateWriteSession = await ProjectTemplateWriteSession.PrepareAsync(
                        client,
                        result.ProjectId,
                        templateLog.TemplateRestorationRequired,
                        PersistTemplateRestorationAsync,
                        diagnostics.WriteProgress,
                        cancellationToken);
                }

                var statusUpdateImporter = new StatusUpdateImporter(client)
                {
                    OnProgress = diagnostics.WriteProgress,
                };
                statusUpdateResult = await statusUpdateImporter.ImportAsync(
                    snapshot,
                    result,
                    inDirectory,
                    cancellationToken);
            }

            var viewWarnings = result.ViewWarningCount;
            var workflowWarnings = 0;
            var workflowsImported = 0;
            if (enableBrowserAutomation)
            {
                diagnostics.SetStage("importing-browser-enrichment");
                System.Diagnostics.Debug.Assert(session is not null);
                await PersistUnresolvedWarningsAsync(
                    importer.Warnings.Count + fieldDefaultWarnings,
                    itemResult.Warnings.Count,
                    viewWarnings,
                    workflowWarningCount: 0);

                var viewImporter = new ViewUiImporter(session, client)
                {
                    OnProgress = diagnostics.WriteProgress,
                };
                await viewImporter.EnrichAsync(
                    snapshot,
                    org,
                    ownerType,
                    result.ProjectNumber,
                    result.ViewNumbers,
                    cancellationToken);
                foreach (var warning in viewImporter.Warnings)
                {
                    diagnostics.WriteProgress($"warning: {warning}");
                }

                viewWarnings += viewImporter.Warnings.Count;
                await PersistUnresolvedWarningsAsync(
                    importer.Warnings.Count + fieldDefaultWarnings,
                    itemResult.Warnings.Count,
                    viewWarnings,
                    workflowWarningCount: 0);

                var workflowImporter = new WorkflowUiImporter(session)
                {
                    RepositoryMapping = repoMapping,
                    UserMapping = userMapping,
                    OrganizationMapping = organizationMapping,
                    OnProgress = diagnostics.WriteProgress,
                };
                await workflowImporter.ImportAsync(snapshot, org, result.ProjectNumber, cancellationToken);
                foreach (var warning in workflowImporter.Warnings)
                {
                    diagnostics.WriteProgress($"warning: {warning}");
                }

                workflowWarnings = workflowImporter.Warnings.Count;
                workflowsImported = workflowImporter.ImportedCount;
                await PersistUnresolvedWarningsAsync(
                    importer.Warnings.Count + fieldDefaultWarnings,
                    itemResult.Warnings.Count,
                    viewWarnings,
                    workflowWarnings);
            }

            if (templateWriteSession is not null)
            {
                diagnostics.SetStage("finalizing-template-state");
                await templateWriteSession.CompleteAsync(snapshot.Project.Template, cancellationToken);
            }
            else
            {
                diagnostics.SetStage("finalizing-template-state");
                await ProjectTemplateWriteSession.SetFinalStateAsync(
                    client,
                    result.ProjectId,
                    snapshot.Project.Template,
                    diagnostics.WriteProgress,
                    cancellationToken);
            }

            var completedProjectLog = await ProjectImportLog.LoadAsync(inDirectory, cancellationToken);
            var previousWarningState = completedProjectLog.HasUnresolvedWarnings;
            var importMarkedComplete = completedProjectLog.TryMarkImportCompleted(
                    enableBrowserAutomation,
                    importer.Warnings.Count + fieldDefaultWarnings,
                    itemResult.Warnings.Count,
                    viewWarnings,
                    workflowWarnings);
            if (importMarkedComplete
                || completedProjectLog.HasUnresolvedWarnings != previousWarningState)
            {
                await completedProjectLog.SaveAsync(inDirectory, cancellationToken);
            }

            var hasCurrentWarnings = importer.Warnings.Count + fieldDefaultWarnings > 0
                || itemResult.Warnings.Count > 0
                || (enableBrowserAutomation && (viewWarnings > 0 || workflowWarnings > 0));
            if (ImportFailureDiagnostics.CanDeletePreviousFailure(
                    completedProjectLog,
                    hasCurrentWarnings))
            {
                diagnostics.DeletePreviousFailure(inDirectory);
            }
            Console.WriteLine(result.Url);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"result={FormatProjectImportOutcome(result.Outcome)} project={result.ProjectNumber}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"items: created={itemResult.Created} resumed={itemResult.Resumed} already-complete={itemResult.AlreadyComplete} skipped={itemResult.Skipped} warnings={itemResult.Warnings.Count}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"status-updates: created={statusUpdateResult.Created} resumed={statusUpdateResult.Resumed} already-complete={statusUpdateResult.AlreadyComplete}"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"views: imported={result.ViewNumbers.Count} warnings={viewWarnings}"));
            if (enableBrowserAutomation)
            {
                Console.WriteLine(fieldDefaultSummary);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"workflows: imported={workflowsImported} warnings={workflowWarnings}"));
            }

            await NotifyUpdateAsync(updateCheck);
            return 0;
        }
        catch (Exception exception)
        {
            importFailure = exception;
            diagnostics.CaptureFailureStage();
            diagnostics.WriteFailure(exception);
            return 1;
        }
    }
});

rootCommand.Subcommands.Add(importCommand);

var mappingInputs = new Option<string[]>("--in")
{
    Description = "Snapshot directories to include. Repeat for multiple projects.",
    Required = true,
    Arity = ArgumentArity.OneOrMore,
};
var mappingOutput = new Option<string?>("--out")
{
    Description = "Destination for missing CSV templates. Defaults to the single input directory.",
};
var mappingCommand = new Command("mapping-templates", "Generate missing mapping CSVs from local snapshots without network access or overwriting edits.")
{
    mappingInputs,
    mappingOutput,
};
mappingCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var inputs = parseResult.GetValue(mappingInputs)!;
    var output = parseResult.GetValue(mappingOutput);
    if (inputs.Length > 1 && output is null)
    {
        Console.Error.WriteLine("error: --out is required for multiple snapshot directories.");
        return 1;
    }

    try
    {
        var snapshots = new List<ProjectSnapshot>();
        foreach (var input in inputs)
        {
            snapshots.Add(await SnapshotFile.LoadAsync(input, cancellationToken));
        }

        await MappingTemplates.WriteAsync(snapshots, output ?? inputs[0], Console.Error.WriteLine, cancellationToken);
        return 0;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});
rootCommand.Subcommands.Add(mappingCommand);

var requirementsCommand = new Command("requirements", "Inspect a snapshot and print the target capabilities required before import.")
{
    inOption,
    ownerTypeOption,
    enableBrowserOption,
};
requirementsCommand.SetAction(async (parseResult, cancellationToken) =>
{
    try
    {
        var directory = parseResult.GetValue(inOption)!;
        var snapshot = await SnapshotFile.LoadAsync(directory, cancellationToken);
        var plan = ImportCapabilityAnalyzer.Analyze(
            snapshot,
            parseResult.GetValue(enableBrowserOption),
            ParseOwnerType(parseResult.GetValue(ownerTypeOption)!));
        Console.WriteLine($"requires-organization-administrator={plan.RequiresOrganizationAdministrator.ToString().ToLowerInvariant()}");
        Console.WriteLine($"requires-project-administrator={plan.RequiresProjectAdministrator.ToString().ToLowerInvariant()}");
        Console.WriteLine($"requires-members-read={plan.RequiresMembersRead.ToString().ToLowerInvariant()}");
        Console.WriteLine($"requires-team-administrator={plan.RequiresTeamAdministrator.ToString().ToLowerInvariant()}");
        Console.WriteLine($"requires-visibility-management={plan.RequiresVisibilityManagement.ToString().ToLowerInvariant()}");
        foreach (var repository in plan.Repositories)
        {
            Console.WriteLine(
                $"repository={repository.SourceRepository} capabilities={ImportCapabilityPreflight.Format(repository.Capabilities)}");
        }

        return 0;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});
rootCommand.Subcommands.Add(requirementsCommand);

// report
var reportInputOption = new Option<string>("--input")
{
    Description = "resume-state.db or a JSON log: verify output, import-error.json, import-log.json or project-import-log.json.",
    Required = true,
};
var reportOutputOption = new Option<string?>("--output")
{
    Description = "HTML file to write. Defaults to the input path with an .html extension.",
};
var reportOverwriteOption = new Option<bool>("--overwrite")
{
    Description = "Explicitly replace an existing HTML output file. The input file is never overwritten.",
};
var reportLanguageOption = new Option<string>("--language")
{
    Description = "Report display language: en (default) or ja. JSON values and evidence are shown as recorded.",
    DefaultValueFactory = _ => "en",
};
reportLanguageOption.AcceptOnlyFromAmong(HtmlReportGenerator.SupportedLanguages);
var reportLogOption = new Option<string>("--log")
{
    Description = "State to report when --input is resume-state.db: item (default) or project.",
    DefaultValueFactory = _ => "item",
};
reportLogOption.AcceptOnlyFromAmong("item", "project");
var reportCommand = new Command("report", "Convert a ghpmv JSON log or resume database into a self-contained HTML report (no network access).")
{
    reportInputOption,
    reportOutputOption,
    reportOverwriteOption,
    reportLanguageOption,
    reportLogOption,
};
reportCommand.SetAction(async (parseResult, cancellationToken) =>
{
    try
    {
        var output = await HtmlReportFile.WriteAsync(
            parseResult.GetValue(reportInputOption)!,
            parseResult.GetValue(reportOutputOption),
            parseResult.GetValue(reportLanguageOption)!,
            parseResult.GetValue(reportOverwriteOption),
            Console.Error.WriteLine,
            cancellationToken,
            parseResult.GetValue(reportLogOption) == "project" ? ProjectImportLog.FileName : ImportLog.FileName);
        Console.WriteLine($"report={output}");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});
rootCommand.Subcommands.Add(reportCommand);

// verify
var verifyOrgOption = new Option<string>("--org")
{
    Description = "Target organization login (or user login with --owner-type user).",
    Required = true,
};
var verifyProjectOption = new Option<int>("--project")
{
    Description = "Project number in the target organization.",
    Required = true,
};
var failOnWarningOption = new Option<bool>("--fail-on-warning")
{
    Description = "Exit with an error when any verification warning is reported.",
};
var reportJsonOption = new Option<string?>("--report-json")
{
    Description = "Write the complete verification result as JSON to this path.",
};
var verifyCategoriesOption = new Option<string?>("--categories")
{
    Description = "Verify only comma-separated categories: Project, Field, Item, View, Workflow, Collaborator, LinkedRepository, StatusUpdate, TeamLink.",
};
verifyCategoriesOption.Validators.Add(result =>
{
    try
    {
        _ = ParseVerifyCategories(result.Tokens.SingleOrDefault()?.Value);
    }
    catch (ArgumentException exception)
    {
        result.AddError(exception.Message);
    }
});

var verifyCommand = new Command("verify", "Verify a migrated project against the source snapshot and report differences.")
{
    verifyOrgOption,
    verifyProjectOption,
    ownerTypeOption,
    inOption,
    repoMappingOption,
    userMappingOption,
    organizationMappingOption,
    teamMappingOption,
    tokenOption,
    targetBaseUrlOption,
    enableBrowserOption,
    browserProfileOption,
    browserBaseUrlOption,
    failOnWarningOption,
    reportJsonOption,
    verifyCategoriesOption,
    noUpdateCheckOption,
    allowSensitiveDiagnosticsOption,
    noHtmlReportOption,
};

verifyCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var apiDiagnostics = new ApiDiagnosticSession();
    using var sensitiveDiagnostics = parseResult.GetValue(allowSensitiveDiagnosticsOption)
        ? new SensitiveApiDiagnostics(Environment.CurrentDirectory, Console.Error.WriteLine, apiDiagnostics)
        : null;
    var org = parseResult.GetValue(verifyOrgOption)!;
    var projectNumber = parseResult.GetValue(verifyProjectOption);
    var ownerType = ParseOwnerType(parseResult.GetValue(ownerTypeOption)!);
    var inDirectory = parseResult.GetValue(inOption)!;
    var baseUrl = parseResult.GetValue(targetBaseUrlOption);
    var updateCheck = StartUpdateCheck(parseResult.GetValue(noUpdateCheckOption));
    var enableBrowserAutomation = parseResult.GetValue(enableBrowserOption);
    var failOnWarning = parseResult.GetValue(failOnWarningOption);
    var reportJsonPath = parseResult.GetValue(reportJsonOption);
    var includedCategories = ParseVerifyCategories(parseResult.GetValue(verifyCategoriesOption));
    var token = parseResult.GetValue(tokenOption)
        ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
        ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN");

    if (string.IsNullOrWhiteSpace(token))
    {
        Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN.");
        return 1;
    }

    var graphQlBaseUrl = baseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(baseUrl);
    using var client = new GitHubGraphQLClient(token, graphQlBaseUrl) { DiagnosticSession = apiDiagnostics };
    client.OnRetry = Console.Error.WriteLine;

    try
    {
        var browserCategoriesRequested = includedCategories is null
            || includedCategories.Contains(VerifyCategories.Field)
            || includedCategories.Contains(VerifyCategories.View)
            || includedCategories.Contains(VerifyCategories.Workflow)
            || includedCategories.Contains(VerifyCategories.Collaborator);
        await using var session = enableBrowserAutomation && browserCategoriesRequested
            ? new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(graphQlBaseUrl, parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(browserProfileOption),
            })
            : null;
        if (session is not null)
        {
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await session.ValidateAuthenticationAsync(apiLogin, cancellationToken);
        }

        var repoMappingPath = parseResult.GetValue(repoMappingOption);
        var repoMapping = repoMappingPath is null
            ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
            : CsvMapping.Load(repoMappingPath);
        var userMappingPath = parseResult.GetValue(userMappingOption);
        var userMapping = userMappingPath is null
            ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
            : CsvMapping.LoadUserMapping(userMappingPath);
        var organizationMappingPath = parseResult.GetValue(organizationMappingOption);
        var organizationMapping = organizationMappingPath is null
            ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
            : CsvMapping.Load(organizationMappingPath);
        var teamMappingPath = parseResult.GetValue(teamMappingOption);
        var teamMapping = teamMappingPath is null
            ? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty
            : CsvMapping.Load(teamMappingPath);
        var verifier = new ProjectVerifier(client)
        {
            OnProgress = Console.Error.WriteLine,
            OwnerType = ownerType,
            RepositoryMapping = repoMapping,
            UserMapping = userMapping,
            OrganizationMapping = organizationMapping,
            TeamMapping = teamMapping,
            IncludedCategories = includedCategories,
        };
        ViewUiExporter? viewExporter = null;
        WorkflowUiExporter? workflowExporter = null;
        CollaboratorUiExporter? collaboratorExporter = null;
        FieldDefaultUiExporter? fieldDefaultExporter = null;
        if (session is not null)
        {
            if (includedCategories is null || includedCategories.Contains(VerifyCategories.Field))
            {
                fieldDefaultExporter = new FieldDefaultUiExporter(session) { OnProgress = Console.Error.WriteLine };
            }
            if (includedCategories is null || includedCategories.Contains(VerifyCategories.View))
            {
                viewExporter = new ViewUiExporter(session) { OnProgress = Console.Error.WriteLine };
            }
            if (includedCategories is null || includedCategories.Contains(VerifyCategories.Workflow))
            {
                workflowExporter = new WorkflowUiExporter(session) { OnProgress = Console.Error.WriteLine };
            }
            if (includedCategories is null || includedCategories.Contains(VerifyCategories.Collaborator))
            {
                collaboratorExporter = new CollaboratorUiExporter(session) { OnProgress = Console.Error.WriteLine };
            }
            verifier.PostExportAsync = async (target, ct) =>
            {
                if (fieldDefaultExporter is not null)
                {
                    target = await fieldDefaultExporter.EnrichAsync(
                        target,
                        org,
                        ownerType,
                        projectNumber,
                        ct);
                }
                if (viewExporter is not null)
                {
                    target = await viewExporter.EnrichAsync(target, org, ownerType, projectNumber, ct);
                }
                if (workflowExporter is not null)
                {
                    target = await workflowExporter.EnrichAsync(target, org, ownerType, projectNumber, ct);
                }
                if (collaboratorExporter is not null)
                {
                    target = await collaboratorExporter.EnrichAsync(target, org, ownerType, projectNumber, ct);
                }
                return target;
            };
        }

        var snapshot = await SnapshotFile.LoadAsync(inDirectory, cancellationToken);
        var report = await verifier.VerifyAsync(snapshot, org, projectNumber, cancellationToken);
        var fieldDefaultWarnings = fieldDefaultExporter?.Warnings ?? [];
        var viewWarnings = viewExporter?.Warnings ?? [];
        var workflowWarnings = workflowExporter?.Warnings ?? [];
        var collaboratorWarnings = collaboratorExporter?.Warnings ?? [];
        report = report
            .WithWarnings(VerifyCategories.Field, fieldDefaultWarnings)
            .WithWarnings("View", viewWarnings)
            .WithWarnings("Workflow", workflowWarnings)
            .WithWarnings("Collaborator", collaboratorWarnings);
        foreach (var warning in fieldDefaultWarnings
            .Concat(viewWarnings)
            .Concat(workflowWarnings)
            .Concat(collaboratorWarnings))
        {
            Console.Error.WriteLine($"warning: {warning}");
        }

        if (reportJsonPath is not null)
        {
            await VerifyReportFile.SaveAsync(report, reportJsonPath, cancellationToken);
            if (!parseResult.GetValue(noHtmlReportOption))
            {
                await HtmlReportFile.WriteBesideAsync([reportJsonPath], Console.Error.WriteLine, cancellationToken);
            }
        }

        WriteVerifyReport(report, categoryScoped: includedCategories is not null);
        await NotifyUpdateAsync(updateCheck);
        return report.ShouldFail(failOnWarning) ? 1 : 0;
    }
    catch (Exception exception) when (exception is GitHubGraphQLException or InvalidOperationException or IOException or FormatException or PlaywrightException or TimeoutException or ArgumentException or JsonException or KeyNotFoundException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});

rootCommand.Subcommands.Add(verifyCommand);

// login: interactive browser sign-in, storage state saved for later automation (M6).
var baseUrlOption = new Option<string>("--base-url")
{
    Description = "GitHub web base URL (e.g. https://TENANT.ghe.com for GHEC with data residency).",
    DefaultValueFactory = _ => "https://github.com",
};
baseUrlOption.Validators.Add(ValidateBrowserBaseUrl);
var statePathOption = new Option<string?>("--state-path")
{
    Description = "File to store the browser sign-in state. Defaults to GHPMV_BROWSER_STATE, then %APPDATA%/ghpmv/browser-state.json.",
};
var profileOption = new Option<string?>("--profile")
{
    Description = "Named profile for the sign-in state (e.g. 'source', 'target'). Stored as %APPDATA%/ghpmv/browser-state.<profile>.json. Use with cross-account migrations.",
};
var expectedLoginOption = new Option<string?>("--expected-login")
{
    Description = "Expected GitHub login. Refuses to save the browser state when a different account signs in.",
};

var loginCommand = new Command("login", "Sign in interactively and store browser state for UI automation.")
{
    baseUrlOption,
    statePathOption,
    profileOption,
    expectedLoginOption,
};

loginCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var baseUrl = parseResult.GetValue(baseUrlOption)!;
    var statePath = parseResult.GetValue(statePathOption);
    var expectedLogin = parseResult.GetValue(expectedLoginOption);

    await using var session = new BrowserSession(new BrowserSessionOptions
    {
        Headless = false,
        BaseUrl = BrowserBaseUrl.NormalizeStandalone(baseUrl),
        StatePath = statePath,
        Profile = parseResult.GetValue(profileOption),
        LoadStoredState = false,
    });

    try
    {
        var accountPrompt = string.IsNullOrWhiteSpace(expectedLogin)
            ? "Complete the GitHub sign-in there"
            : $"Sign in as '{expectedLogin}'";
        Console.Error.WriteLine(
            $"Opening a fresh browser session. {accountPrompt} (2FA/SSO/passkey included)...");
        var timeout = TimeSpan.FromMinutes(5);
        var login = string.IsNullOrWhiteSpace(expectedLogin)
            ? await session.LoginAsync(timeout, cancellationToken)
            : await session.LoginAsAsync(timeout, expectedLogin, cancellationToken);
        Console.Error.WriteLine($"Signed in as '{login}'. Browser state saved to {session.StatePath}");
        return 0;
    }
    catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or System.TimeoutException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});

rootCommand.Subcommands.Add(loginCommand);

// setup: install prerequisites (Playwright Chromium).
var browsersOption = new Option<bool>("--browsers")
{
    Description = "Install the Playwright Chromium browser used for UI automation.",
};

var setupCommand = new Command("setup", "Install prerequisites such as Playwright browsers.")
{
    browsersOption,
};

var fixtureUiOption = new Option<bool>("--fixture-ui")
{
    Description = "Create the standard test fixture Views and Workflows on an existing project using browser automation.",
};
var fixtureFieldSumDriftOption = new Option<bool>("--fixture-field-sum-drift")
{
    Description = "Apply the standard field-sum, Board column-limit, and Board column-visibility drift to an existing fixture Project using browser automation.",
};
var fixtureRoadmapDisplayDriftOption = new Option<bool>("--fixture-roadmap-display-drift")
{
    Description = "Disable project-shared Roadmap title truncation while preserving hidden dates.",
};
var fixtureRoadmapDateDisplayDriftOption = new Option<bool>("--fixture-roadmap-date-display-drift")
{
    Description = "Enable project-shared Roadmap date display while preserving title truncation.",
};
var fixtureFieldSumRenderCheckOption = new Option<bool>("--fixture-field-sum-render-check")
{
    Description = "Verify visible grouped-header Field sum rendering on an existing standard fixture Project.",
};
var fixtureRoadmapDateDisplayRenderCheckOption = new Option<bool>("--fixture-roadmap-date-display-render-check")
{
    Description = "Verify the date-only Roadmap display drift renders truncated titles with visible dates.",
};
var fixtureRoadmapTitleDisplayRenderCheckOption = new Option<bool>("--fixture-roadmap-title-display-render-check")
{
    Description = "Verify the title-only Roadmap display drift renders full titles with hidden dates.",
};
var fixtureFieldDefaultCheckOption = new Option<bool>("--fixture-field-default-check")
{
    Description = "Create a disposable draft and verify that the standard fixture field defaults are applied.",
};
var fixtureFieldDefaultDriftOption = new Option<bool>("--fixture-field-default-drift")
{
    Description = "Apply deliberate Text, Number, and Single-select default drift to an existing fixture Project.",
};
var fixtureFieldDefaultCleanupItemOption = new Option<string?>("--fixture-field-default-cleanup-item")
{
    Description = "Delete this field-default check draft item after explicit cleanup consent.",
};
var fixtureFieldDefaultCleanupTitleOption = new Option<string?>("--fixture-field-default-cleanup-title")
{
    Description = "Title of the field-default check draft selected for cleanup.",
};
var fixtureOption = new Option<bool>("--fixture")
{
    Description = "Create the standard API-backed test fixture repository/project.",
};
var fixtureOrgOption = new Option<string?>("--fixture-org")
{
    Description = "Organization login that owns the fixture used with fixture creation or browser fixture checks.",
};
var fixtureProjectOption = new Option<int?>("--fixture-project")
{
    Description = "Existing standard fixture Project number used by browser fixture operations.",
};
var fixtureTitleOption = new Option<string>("--fixture-title")
{
    Description = "Project title used with --fixture.",
    DefaultValueFactory = _ => "gpm-fixture",
};
var fixtureRepoOption = new Option<string>("--fixture-repo")
{
    Description = "Repository short name used by the fixture Auto-add workflows.",
    DefaultValueFactory = _ => "fixture-repo",
};
var fixtureRequireNewOption = new Option<bool>("--fixture-require-new")
{
    Description = "Fail before writing when the fixture project title or repository already exists.",
};
var fixtureAllowExistingEmptyRepoOption = new Option<bool>("--fixture-allow-existing-empty-repo")
{
    Description = "With --fixture-require-new, permit only an explicitly prepared repository with no contents or issues.",
};
var fixtureTeamOption = new Option<string?>("--fixture-team")
{
    Description = "Existing dedicated Team slug to link to the API-backed fixture Project.",
};
var setupBrowserProfileOption = new Option<string?>("--browser-profile")
{
    Description = "Named browser profile from 'ghpmv login --profile <name>' used by browser fixture operations.",
};
var setupApiBaseUrlOption = new Option<string?>("--api-base-url")
{
    Description = "GraphQL API base URL used with --fixture, e.g. https://api.TENANT.ghe.com or https://api.TENANT.ghe.com/graphql. Defaults to https://api.github.com/graphql.",
};
setupApiBaseUrlOption.Validators.Add(ValidateBaseUrl);

setupCommand.Options.Add(fixtureOption);
setupCommand.Options.Add(fixtureUiOption);
setupCommand.Options.Add(fixtureFieldSumDriftOption);
setupCommand.Options.Add(fixtureRoadmapDisplayDriftOption);
setupCommand.Options.Add(fixtureRoadmapDateDisplayDriftOption);
setupCommand.Options.Add(fixtureFieldSumRenderCheckOption);
setupCommand.Options.Add(fixtureRoadmapDateDisplayRenderCheckOption);
setupCommand.Options.Add(fixtureRoadmapTitleDisplayRenderCheckOption);
setupCommand.Options.Add(fixtureFieldDefaultCheckOption);
setupCommand.Options.Add(fixtureFieldDefaultDriftOption);
setupCommand.Options.Add(fixtureFieldDefaultCleanupItemOption);
setupCommand.Options.Add(fixtureFieldDefaultCleanupTitleOption);
setupCommand.Options.Add(fixtureOrgOption);
setupCommand.Options.Add(fixtureProjectOption);
setupCommand.Options.Add(fixtureTitleOption);
setupCommand.Options.Add(fixtureRepoOption);
setupCommand.Options.Add(fixtureRequireNewOption);
setupCommand.Options.Add(confirmDeletePendingProjectOption);
setupCommand.Options.Add(fixtureAllowExistingEmptyRepoOption);
setupCommand.Options.Add(fixtureTeamOption);
setupCommand.Options.Add(setupBrowserProfileOption);
setupCommand.Options.Add(browserBaseUrlOption);
setupCommand.Options.Add(tokenOption);
setupCommand.Options.Add(setupApiBaseUrlOption);

setupCommand.Validators.Add(result =>
{
    if (result.GetResult(confirmDeletePendingProjectOption) is not null && !result.GetValue(fixtureOption))
    {
        result.AddError("--confirm-delete-pending-project requires --fixture on setup.");
    }

    if (result.GetValue(fixtureRequireNewOption) && !result.GetValue(fixtureOption))
    {
        result.AddError("--fixture-require-new requires --fixture.");
    }

    if (result.GetValue(fixtureAllowExistingEmptyRepoOption) && !result.GetValue(fixtureRequireNewOption))
    {
        result.AddError("--fixture-allow-existing-empty-repo requires --fixture-require-new.");
    }

    if (result.GetValue(fixtureOption) && string.IsNullOrWhiteSpace(result.GetValue(fixtureOrgOption)))
    {
        result.AddError("--fixture requires --fixture-org.");
    }

    if (!result.GetValue(fixtureUiOption)
        && !result.GetValue(fixtureFieldSumDriftOption)
        && !result.GetValue(fixtureRoadmapDisplayDriftOption)
        && !result.GetValue(fixtureRoadmapDateDisplayDriftOption)
        && !result.GetValue(fixtureFieldSumRenderCheckOption)
        && !result.GetValue(fixtureRoadmapDateDisplayRenderCheckOption)
        && !result.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption)
        && !result.GetValue(fixtureFieldDefaultCheckOption)
        && !result.GetValue(fixtureFieldDefaultDriftOption)
        && result.GetValue(fixtureFieldDefaultCleanupItemOption) is null
        && result.GetValue(fixtureFieldDefaultCleanupTitleOption) is null)
    {
        return;
    }

    if ((result.GetValue(fixtureFieldSumDriftOption)
            || result.GetValue(fixtureRoadmapDisplayDriftOption)
            || result.GetValue(fixtureRoadmapDateDisplayDriftOption)
            || result.GetValue(fixtureFieldSumRenderCheckOption)
            || result.GetValue(fixtureRoadmapDateDisplayRenderCheckOption)
            || result.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption)
            || result.GetValue(fixtureFieldDefaultCheckOption)
            || result.GetValue(fixtureFieldDefaultDriftOption)
            || result.GetValue(fixtureFieldDefaultCleanupItemOption) is not null)
        && (result.GetValue(fixtureOption) || result.GetValue(fixtureUiOption)))
    {
        result.AddError("Fixture checks and drift operations cannot be combined with --fixture or --fixture-ui.");
    }

    var fixtureBrowserOperationCount = new[]
    {
        result.GetValue(fixtureFieldSumDriftOption),
        result.GetValue(fixtureRoadmapDisplayDriftOption),
        result.GetValue(fixtureRoadmapDateDisplayDriftOption),
        result.GetValue(fixtureFieldSumRenderCheckOption),
        result.GetValue(fixtureRoadmapDateDisplayRenderCheckOption),
        result.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption),
        result.GetValue(fixtureFieldDefaultCheckOption),
        result.GetValue(fixtureFieldDefaultDriftOption),
        result.GetValue(fixtureFieldDefaultCleanupItemOption) is not null,
    }.Count(enabled => enabled);
    if (fixtureBrowserOperationCount > 1)
    {
        result.AddError("Only one fixture check or drift operation can run at a time.");
    }

    if ((result.GetValue(fixtureFieldDefaultCleanupItemOption) is null)
        != (result.GetValue(fixtureFieldDefaultCleanupTitleOption) is null))
    {
        result.AddError("--fixture-field-default-cleanup-item and --fixture-field-default-cleanup-title must be provided together.");
    }

    if (string.IsNullOrWhiteSpace(result.GetValue(fixtureOrgOption)))
    {
        result.AddError("Browser fixture operations require --fixture-org.");
    }

    if (!result.GetValue(fixtureOption) && result.GetValue(fixtureProjectOption) is null)
    {
        result.AddError("Browser fixture operations require --fixture-project unless --fixture-ui is combined with --fixture.");
    }
});

setupCommand.Options.Add(allowSensitiveDiagnosticsOption);
setupCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var apiDiagnostics = new ApiDiagnosticSession();
    using var sensitiveDiagnostics = parseResult.GetValue(allowSensitiveDiagnosticsOption)
        ? new SensitiveApiDiagnostics(Environment.CurrentDirectory, Console.Error.WriteLine, apiDiagnostics)
        : null;
    if (!parseResult.GetValue(browsersOption)
        && !parseResult.GetValue(fixtureOption)
        && !parseResult.GetValue(fixtureUiOption)
        && !parseResult.GetValue(fixtureFieldSumDriftOption)
        && !parseResult.GetValue(fixtureRoadmapDisplayDriftOption)
        && !parseResult.GetValue(fixtureRoadmapDateDisplayDriftOption)
        && !parseResult.GetValue(fixtureFieldSumRenderCheckOption)
        && !parseResult.GetValue(fixtureRoadmapDateDisplayRenderCheckOption)
        && !parseResult.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption)
        && !parseResult.GetValue(fixtureFieldDefaultCheckOption)
        && !parseResult.GetValue(fixtureFieldDefaultDriftOption)
        && parseResult.GetValue(fixtureFieldDefaultCleanupItemOption) is null
        && parseResult.GetValue(fixtureFieldDefaultCleanupTitleOption) is null)
    {
        Console.Error.WriteLine("Nothing to install or check. Use --browsers, --fixture, --fixture-ui, or a fixture check/drift option.");
        return 1;
    }

    if (parseResult.GetValue(browsersOption))
    {
        Console.Error.WriteLine("Installing the Playwright Chromium browser...");
        var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
        Console.Error.WriteLine(exitCode == 0
            ? "Chromium installed."
            : string.Create(CultureInfo.InvariantCulture, $"Playwright install failed with exit code {exitCode}."));
        if (exitCode != 0)
        {
            return exitCode;
        }
    }

    if (parseResult.GetValue(fixtureFieldDefaultCleanupItemOption) is { } cleanupItemId)
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var observer = new FieldDefaultFixtureObserver(client)
            {
                OnProgress = Console.Error.WriteLine,
            };
            await observer.DeleteDraftAsync(
                org,
                projectNumber,
                cleanupItemId,
                parseResult.GetValue(fixtureFieldDefaultCleanupTitleOption)!,
                cancellationToken);
            Console.Error.WriteLine(
                $"Fixture field-default draft cleanup verified: project=#{projectNumber} item={cleanupItemId}");
            return 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (parseResult.GetValue(fixtureFieldSumRenderCheckOption)
        || parseResult.GetValue(fixtureRoadmapDateDisplayRenderCheckOption)
        || parseResult.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption))
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            await using var browserSession = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await browserSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);

            var projectData = await client.QueryAsync(
                """
                query($login: String!, $number: Int!) {
                  organization(login: $login) {
                    projectV2(number: $number) {
                      views(first: 100) { nodes { number name } }
                    }
                  }
                }
                """,
                new { login = org, number = projectNumber },
                cancellationToken);
            var expectedNames = new HashSet<string>(
                [
                    "View 1",
                    "Fixture Board",
                    "Fixture Iteration Board",
                    "Fixture Roadmap",
                    "Fixture Roadmap Dates Hidden",
                ],
                StringComparer.Ordinal);
            var viewNumbers = projectData
                .GetProperty("organization")
                .GetProperty("projectV2")
                .GetProperty("views")
                .GetProperty("nodes")
                .EnumerateArray()
                .Where(node => expectedNames.Contains(node.GetProperty("name").GetString() ?? ""))
                .GroupBy(node => node.GetProperty("name").GetString()!, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group =>
                    {
                        var matches = group.ToArray();
                        if (matches.Length != 1)
                        {
                            throw new InvalidOperationException(
                                $"Expected exactly one target View named '{group.Key}', found {matches.Length}.");
                        }

                        return matches[0].GetProperty("number").GetInt32();
                    },
                    StringComparer.Ordinal);
            if (viewNumbers.Count != expectedNames.Count)
            {
                var missing = expectedNames.Where(name => !viewNumbers.ContainsKey(name));
                throw new InvalidOperationException($"Missing target fixture Views: {string.Join(", ", missing)}.");
            }

            var observer = new FieldSumRenderingObserver(browserSession)
            {
                OnProgress = Console.Error.WriteLine,
            };
            var expected = parseResult.GetValue(fixtureRoadmapDateDisplayRenderCheckOption)
                ? FixtureUiSnapshotFactory.CreateRoadmapDateDisplayDrift()
                : parseResult.GetValue(fixtureRoadmapTitleDisplayRenderCheckOption)
                    ? FixtureUiSnapshotFactory.CreateRoadmapDisplayDrift()
                    : FixtureUiSnapshotFactory.Create();
            await observer.ValidateFixtureAsync(
                expected,
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                viewNumbers,
                cancellationToken);
            await new BoardColumnLimitObserver(browserSession)
            {
                OnProgress = Console.Error.WriteLine,
            }.ValidateFixtureAsync(
                expected,
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                viewNumbers,
                cancellationToken);
            await new BoardColumnVisibilityObserver(browserSession)
            {
                OnProgress = Console.Error.WriteLine,
            }.ValidateFixtureAsync(
                expected,
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                viewNumbers,
                cancellationToken);
            Console.Error.WriteLine(
                $"Fixture field-sum, Board-limit, and Board-visibility rendering verified: project=#{projectNumber} views={viewNumbers.Count}");
            return 0;
        }
        catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (parseResult.GetValue(fixtureFieldDefaultCheckOption))
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            await using var browserSession = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await browserSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);
            var observer = new FieldDefaultFixtureObserver(client, browserSession)
            {
                OnProgress = Console.Error.WriteLine,
            };
            var result = await observer.ValidateStandardFixtureAsync(
                org,
                projectNumber,
                cleanupDraft: false,
                cancellationToken);
            Console.Error.WriteLine(
                $"Fixture field defaults functionally verified: project=#{projectNumber} fields=4 draft={result.ItemId} title='{result.Title}' cleanup=pending");
            return 0;
        }
        catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (parseResult.GetValue(fixtureFieldDefaultDriftOption))
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            await using var browserSession = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await browserSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);

            var importer = new FieldDefaultUiImporter(browserSession)
            {
                OnProgress = Console.Error.WriteLine,
            };
            await importer.ImportAsync(
                FixtureUiSnapshotFactory.CreateFieldDefaultDrift(
                    parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo"),
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                cancellationToken);
            foreach (var warning in importer.Warnings)
            {
                Console.Error.WriteLine($"warning: {warning}");
            }

            Console.Error.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Fixture field-default drift applied: project=#{projectNumber} fields={importer.AppliedCount} warnings={importer.Warnings.Count}"));
            return importer.Warnings.Count == 0 ? 0 : 1;
        }
        catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (parseResult.GetValue(fixtureFieldSumDriftOption))
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            await using var browserSession = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await browserSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);

            var snapshot = FixtureUiSnapshotFactory.CreateFieldSumDrift(
                parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo");
            var view = snapshot.Views.Single(candidate =>
                string.Equals(candidate.Name, "View 1", StringComparison.Ordinal));
            var board = snapshot.Views.Single(candidate =>
                string.Equals(candidate.Name, "Fixture Board", StringComparison.Ordinal));
            var projectData = await client.QueryAsync(
                """
                query($login: String!, $number: Int!) {
                  organization(login: $login) {
                    projectV2(number: $number) {
                      views(first: 100) { nodes { number name } }
                    }
                  }
                }
                """,
                new { login = org, number = projectNumber },
                cancellationToken);
            var targetViews = projectData
                .GetProperty("organization")
                .GetProperty("projectV2")
                .GetProperty("views")
                .GetProperty("nodes")
                .EnumerateArray()
                .Where(node => string.Equals(
                    node.GetProperty("name").GetString(),
                    view.Name,
                    StringComparison.Ordinal))
                .ToArray();
            if (targetViews.Length != 1)
            {
                Console.Error.WriteLine(
                    $"error: expected exactly one target View named '{view.Name}', found {targetViews.Length}.");
                return 1;
            }

            var targetViewNumber = targetViews[0].GetProperty("number").GetInt32();
            var viewImporter = new ViewUiImporter(browserSession, client) { OnProgress = Console.Error.WriteLine };
            await viewImporter.ApplyFieldSumAsync(
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                targetViewNumber,
                view.Name,
                view.Ui!.FieldSum!,
                cancellationToken);
            var targetBoardViews = projectData
                .GetProperty("organization")
                .GetProperty("projectV2")
                .GetProperty("views")
                .GetProperty("nodes")
                .EnumerateArray()
                .Where(node => string.Equals(
                    node.GetProperty("name").GetString(),
                    board.Name,
                    StringComparison.Ordinal))
                .ToArray();
            if (targetBoardViews.Length != 1)
            {
                Console.Error.WriteLine(
                    $"error: expected exactly one target View named '{board.Name}', found {targetBoardViews.Length}.");
                return 1;
            }

            await viewImporter.ApplyBoardColumnLimitsAsync(
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                targetBoardViews[0].GetProperty("number").GetInt32(),
                board,
                snapshot.Fields,
                cancellationToken);
            foreach (var driftedBoard in snapshot.Views.Where(candidate =>
                         candidate.Ui?.VisibleColumns is not null
                         && candidate.Layout == "BOARD_LAYOUT"))
            {
                var matches = projectData
                    .GetProperty("organization")
                    .GetProperty("projectV2")
                    .GetProperty("views")
                    .GetProperty("nodes")
                    .EnumerateArray()
                    .Where(node => string.Equals(
                        node.GetProperty("name").GetString(),
                        driftedBoard.Name,
                        StringComparison.Ordinal))
                    .ToArray();
                if (matches.Length != 1)
                {
                    Console.Error.WriteLine(
                        $"error: expected exactly one target View named '{driftedBoard.Name}', found {matches.Length}.");
                    return 1;
                }

                await viewImporter.ApplyBoardColumnVisibilityAsync(
                    org,
                    ProjectOwnerType.Organization,
                    projectNumber,
                    matches[0].GetProperty("number").GetInt32(),
                    driftedBoard,
                    snapshot.Fields,
                    cancellationToken);
            }
            foreach (var warning in viewImporter.Warnings)
            {
                Console.Error.WriteLine($"warning: {warning}");
            }

            Console.Error.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Fixture field-sum, Board-limit, and Board-visibility drift applied: project=#{projectNumber} viewWarnings={viewImporter.Warnings.Count}"));
            return viewImporter.Warnings.Count == 0 ? 0 : 1;
        }
        catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (parseResult.GetValue(fixtureRoadmapDisplayDriftOption)
        || parseResult.GetValue(fixtureRoadmapDateDisplayDriftOption))
    {
        try
        {
            var org = parseResult.GetValue(fixtureOrgOption)!;
            var projectNumber = parseResult.GetValue(fixtureProjectOption)!.Value;
            var token = parseResult.GetValue(tokenOption)
                ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
                ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
                return 1;
            }

            var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
            var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
            await using var browserSession = new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
            using var client = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
            client.OnRetry = Console.Error.WriteLine;
            var apiLogin = await client.GetViewerLoginAsync(cancellationToken);
            await browserSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);

            var snapshot = parseResult.GetValue(fixtureRoadmapDateDisplayDriftOption)
                ? FixtureUiSnapshotFactory.CreateRoadmapDateDisplayDrift(
                    parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo")
                : FixtureUiSnapshotFactory.CreateRoadmapDisplayDrift(
                    parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo");
            var view = snapshot.Views.Single(candidate =>
                string.Equals(candidate.Name, "Fixture Roadmap", StringComparison.Ordinal));
            var projectData = await client.QueryAsync(
                """
                query($login: String!, $number: Int!) {
                  organization(login: $login) {
                    projectV2(number: $number) {
                      views(first: 100) { nodes { number name } }
                    }
                  }
                }
                """,
                new { login = org, number = projectNumber },
                cancellationToken);
            var targetViews = projectData
                .GetProperty("organization")
                .GetProperty("projectV2")
                .GetProperty("views")
                .GetProperty("nodes")
                .EnumerateArray()
                .Where(node => string.Equals(
                    node.GetProperty("name").GetString(),
                    view.Name,
                    StringComparison.Ordinal))
                .ToArray();
            if (targetViews.Length != 1)
            {
                Console.Error.WriteLine(
                    $"error: expected exactly one target View named '{view.Name}', found {targetViews.Length}.");
                return 1;
            }

            var roadmap = view.Ui!.Roadmap!;
            var viewImporter = new ViewUiImporter(browserSession) { OnProgress = Console.Error.WriteLine };
            await viewImporter.ApplyRoadmapDisplayOptionsAsync(
                org,
                ProjectOwnerType.Organization,
                projectNumber,
                targetViews[0].GetProperty("number").GetInt32(),
                view.Name,
                roadmap.TruncateTitles!.Value,
                roadmap.ShowDateFields!.Value,
                cancellationToken);
            foreach (var warning in viewImporter.Warnings)
            {
                Console.Error.WriteLine($"warning: {warning}");
            }

            Console.Error.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Fixture Roadmap {(parseResult.GetValue(fixtureRoadmapDateDisplayDriftOption) ? "date-display" : "title-truncation")} drift applied: project=#{projectNumber} viewWarnings={viewImporter.Warnings.Count}"));
            return viewImporter.Warnings.Count == 0 ? 0 : 1;
        }
        catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    BrowserSession? authenticatedFixtureUiSession = null;
    int? createdFixtureProjectNumber = null;
    FixtureProjectSetupResult? fixtureResult = null;
    if (parseResult.GetValue(fixtureOption))
    {
        var token = parseResult.GetValue(tokenOption)
            ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
            ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
            ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
            return 1;
        }

        var baseUrl = parseResult.GetValue(setupApiBaseUrlOption);
        var graphQlBaseUri = baseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(baseUrl);
        using var graphQl = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
        graphQl.OnRetry = Console.Error.WriteLine;
        using var rest = new GitHubRestClient(token, graphQlBaseUri is null ? null : GitHubRestClient.ToRestBaseUri(graphQlBaseUri)) { DiagnosticSession = apiDiagnostics };
        rest.OnRetry = Console.Error.WriteLine;
        var fixturePreflightCompleted = false;
        async Task ValidateFixtureBeforeWriteAsync(CancellationToken ct)
        {
            if (fixturePreflightCompleted)
            {
                return;
            }

            await ImportCapabilityPreflight.ValidateAsync(
                new ImportCapabilityPlan(
                    RequiresOrganizationAdministrator: true,
                    RequiresProjectAdministrator: false,
                    RequiresMembersRead: false,
                    RequiresVisibilityManagement: false,
                    []),
                parseResult.GetValue(fixtureOrgOption)!,
                System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
                rest,
                ct);
            if (parseResult.GetValue(fixtureUiOption) && authenticatedFixtureUiSession is null)
            {
                var browserSession = new BrowserSession(new BrowserSessionOptions
                {
                    BaseUrl = BrowserBaseUrl.Resolve(
                        graphQlBaseUri,
                        parseResult.GetValue(browserBaseUrlOption)),
                    Profile = parseResult.GetValue(setupBrowserProfileOption),
                });
                try
                {
                    var apiLogin = await graphQl.GetViewerLoginAsync(ct);
                    await browserSession.ValidateAuthenticationAsync(apiLogin, ct);
                    authenticatedFixtureUiSession = browserSession;
                }
                catch
                {
                    await browserSession.DisposeAsync();
                    throw;
                }
            }

            fixturePreflightCompleted = true;
        }

        var fixtureOperationDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ghpmv",
            "fixture-operations");
        var builder = new FixtureProjectBuilder(graphQl, rest)
        {
            OnProgress = Console.Error.WriteLine,
            OperationLogDirectory = fixtureOperationDirectory,
            RequireNewResources = parseResult.GetValue(fixtureRequireNewOption),
            ConfirmedPendingProjectDeletionId = parseResult.GetValue(confirmDeletePendingProjectOption),
            AllowExistingEmptyRepository = parseResult.GetValue(fixtureAllowExistingEmptyRepoOption),
            IncludeRoadmapRenderingItem = parseResult.GetValue(fixtureUiOption),
            BeforeWriteAsync = ValidateFixtureBeforeWriteAsync,
        };
        try
        {
            fixtureResult = await builder.CreateAsync(
                parseResult.GetValue(fixtureOrgOption)!,
                parseResult.GetValue(fixtureTitleOption) ?? "gpm-fixture",
                parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo",
                parseResult.GetValue(fixtureTeamOption),
                cancellationToken);
            Console.WriteLine(fixtureResult.Url);
            var fixtureDisposition = fixtureResult.Created
                ? "created"
                : fixtureResult.OwnedByOperation
                    ? "resumed"
                    : "already existed";
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Fixture project {fixtureDisposition}: #{fixtureResult.ProjectNumber}"));
            createdFixtureProjectNumber = fixtureResult.ProjectNumber;
        }
        catch (Exception exception) when (exception is PlaywrightException or GitHubGraphQLException or InvalidOperationException or IOException or HttpRequestException or TimeoutException or ArgumentException or FormatException or System.Text.Json.JsonException)
        {
            if (authenticatedFixtureUiSession is not null)
            {
                await authenticatedFixtureUiSession.DisposeAsync();
                authenticatedFixtureUiSession = null;
            }

            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    if (!parseResult.GetValue(fixtureUiOption))
    {
        return 0;
    }

    try
    {
        var org = parseResult.GetValue(fixtureOrgOption)!;
        var projectNumber = parseResult.GetValue(fixtureProjectOption) ?? createdFixtureProjectNumber;
        if (projectNumber is null)
        {
            Console.Error.WriteLine("error: --fixture-ui requires --fixture-project unless it is combined with --fixture.");
            return 1;
        }

        var snapshot = FixtureUiSnapshotFactory.Create(parseResult.GetValue(fixtureRepoOption) ?? "fixture-repo");
        var fixtureUiFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot);

        var apiBaseUrl = parseResult.GetValue(setupApiBaseUrlOption);
        var deployment = apiBaseUrl is null
            ? "api.github.com"
            : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl).Host;
        var fixtureViewOperationDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ghpmv",
            "fixture-view-operations",
            deployment,
            org.ToLowerInvariant(),
            projectNumber.Value.ToString(CultureInfo.InvariantCulture));
        var uiCompletionPath = Path.Combine(fixtureViewOperationDirectory, "fixture-ui-complete");
        using var fixtureUiOperationLock = FixtureUiOperation.AcquireLock(fixtureViewOperationDirectory);
        if (fixtureResult?.ShouldSkipUiSetup(
                projectExplicitlySelected: parseResult.GetValue(fixtureProjectOption) is not null,
                uiSetupCompleted: FixtureUiOperation.IsCompleted(
                    uiCompletionPath,
                    projectNumber.Value,
                    fixtureUiFingerprint)) is true)
        {
            if (authenticatedFixtureUiSession is not null)
            {
                await authenticatedFixtureUiSession.DisposeAsync();
                authenticatedFixtureUiSession = null;
            }

            Console.Error.WriteLine(fixtureResult.OwnedByOperation
                ? "Fixture UI setup already completed; skipping --fixture-ui to avoid duplicating workflows. To force UI setup, run setup --fixture-ui with --fixture-project <number> explicitly."
                : "Fixture project already existed and is not owned by this operation; skipping --fixture-ui to avoid modifying an unrelated Project. To force UI setup, run setup --fixture-ui with --fixture-project <number> explicitly.");
            return 0;
        }

        var token = parseResult.GetValue(tokenOption)
            ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
            ?? Environment.GetEnvironmentVariable("GHPMV_TOKEN")
            ?? Environment.GetEnvironmentVariable("GHPMV_TEST_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.Error.WriteLine("error: no token provided. Use --token or set GITHUB_TOKEN / GHPMV_TOKEN / GHPMV_TEST_TOKEN.");
            return 1;
        }

        var graphQlBaseUri = apiBaseUrl is null ? null : GitHubGraphQLClient.NormalizeBaseUrl(apiBaseUrl);
        var fixtureUiSession = authenticatedFixtureUiSession
            ?? new BrowserSession(new BrowserSessionOptions
            {
                BaseUrl = BrowserBaseUrl.Resolve(
                    graphQlBaseUri,
                    parseResult.GetValue(browserBaseUrlOption)),
                Profile = parseResult.GetValue(setupBrowserProfileOption),
            });
        await using var fixtureUiSessionScope = fixtureUiSession;
        using var fixtureUiClient = new GitHubGraphQLClient(token, graphQlBaseUri) { DiagnosticSession = apiDiagnostics };
        fixtureUiClient.OnRetry = Console.Error.WriteLine;
        if (authenticatedFixtureUiSession is null)
        {
            var apiLogin = await fixtureUiClient.GetViewerLoginAsync(cancellationToken);
            await fixtureUiSession.ValidateAuthenticationAsync(apiLogin, cancellationToken);
        }

        if (!parseResult.GetValue(fixtureOption))
        {
            var existingFixture = await new ProjectExporter(fixtureUiClient)
            {
                Sections = ProjectExportSections.Items,
            }.ExportAsync(org, projectNumber.Value, cancellationToken);
            if (!existingFixture.Items.Any(FixtureProjectBuilder.IsRoadmapRenderingItem))
            {
                throw new InvalidOperationException(
                    $"Project #{projectNumber.Value} does not contain the unarchived, dated Roadmap rendering item. "
                    + "Create the browser fixture with setup --fixture --fixture-ui.");
            }
        }

        File.Delete(uiCompletionPath);

        var apiViewImporter = new ProjectImporter(fixtureUiClient)
        {
            OperationLogDirectory = fixtureViewOperationDirectory,
            BrowserViewEnrichmentPlanned = true,
            BrowserFieldDefaultEnrichmentPlanned = true,
            OnProgress = Console.Error.WriteLine,
        };
        var viewNumbers = await apiViewImporter.ImportViewsIntoAsync(
            snapshot,
            org,
            projectNumber.Value,
            cancellationToken);
        var viewImporter = new ViewUiImporter(fixtureUiSession, fixtureUiClient) { OnProgress = Console.Error.WriteLine };
        var fieldDefaultImporter = new FieldDefaultUiImporter(fixtureUiSession) { OnProgress = Console.Error.WriteLine };
        await fieldDefaultImporter.ImportAsync(
            snapshot,
            org,
            ProjectOwnerType.Organization,
            projectNumber.Value,
            cancellationToken);
        foreach (var warning in fieldDefaultImporter.Warnings)
        {
            Console.Error.WriteLine($"warning: {warning}");
        }

        await viewImporter.EnrichAsync(
            snapshot,
            org,
            ProjectOwnerType.Organization,
            projectNumber.Value,
            viewNumbers,
            cancellationToken);
        foreach (var warning in viewImporter.Warnings)
        {
            Console.Error.WriteLine($"warning: {warning}");
        }

        var workflowImporter = new WorkflowUiImporter(fixtureUiSession) { OnProgress = Console.Error.WriteLine };
        await workflowImporter.ImportAsync(snapshot, org, projectNumber.Value, cancellationToken);
        foreach (var warning in workflowImporter.Warnings)
        {
            Console.Error.WriteLine($"warning: {warning}");
        }

        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Fixture UI applied: fieldDefaults={fieldDefaultImporter.AppliedCount} views={viewNumbers.Count} workflows={workflowImporter.ImportedCount} fieldDefaultWarnings={fieldDefaultImporter.Warnings.Count} viewWarnings={apiViewImporter.Warnings.Count + viewImporter.Warnings.Count} workflowWarnings={workflowImporter.Warnings.Count}"));
        var uiSetupSucceeded = apiViewImporter.Warnings.Count == 0
            && fieldDefaultImporter.Warnings.Count == 0
            && viewImporter.Warnings.Count == 0
            && workflowImporter.Warnings.Count == 0;
        if (uiSetupSucceeded)
        {
            await FixtureUiOperation.MarkCompletedAsync(
                uiCompletionPath,
                projectNumber.Value,
                fixtureUiFingerprint,
                CancellationToken.None);
        }

        return uiSetupSucceeded ? 0 : 1;
    }
    catch (Exception exception) when (exception is PlaywrightException or InvalidOperationException or IOException or TimeoutException or GitHubGraphQLException or ArgumentException or FormatException)
    {
        Console.Error.WriteLine($"error: {exception.Message}");
        return 1;
    }
});

rootCommand.Subcommands.Add(setupCommand);

return await rootCommand.Parse(args).InvokeAsync();

// Maps the validated --owner-type value to the core enum.
static ProjectOwnerType ParseOwnerType(string value)
    => string.Equals(value, "user", StringComparison.OrdinalIgnoreCase) ? ProjectOwnerType.User : ProjectOwnerType.Organization;

// Rejects --base-url / --target-base-url values that cannot be normalized to a GraphQL endpoint.
static void ValidateBaseUrl(System.CommandLine.Parsing.OptionResult result)
{
    var value = result.GetValueOrDefault<string?>();
    if (value is null)
    {
        return;
    }

    try
    {
        GitHubGraphQLClient.NormalizeBaseUrl(value);
    }
    catch (Exception exception) when (exception is FormatException or ArgumentException)
    {
        result.AddError($"{result.IdentifierToken?.Value ?? "--base-url"}: a valid absolute HTTPS API URL is required (HTTP is allowed only for loopback).");
    }
}

// Rejects malformed web origins. API/web pairing is validated after both values are parsed.
static void ValidateBrowserBaseUrl(System.CommandLine.Parsing.OptionResult result)
{
    var value = result.GetValueOrDefault<string?>();
    if (value is null)
    {
        return;
    }

    try
    {
        BrowserBaseUrl.NormalizeStandalone(value);
    }
    catch (Exception exception) when (exception is FormatException or ArgumentException)
    {
        result.AddError($"{result.IdentifierToken?.Value ?? "--browser-base-url"}: invalid browser base URL.");
    }
}

static IReadOnlySet<string>? ParseVerifyCategories(string? value)
{
    if (value is null)
    {
        return null;
    }

    var categories = value
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(category => VerifyCategories.All.FirstOrDefault(
            supported => string.Equals(supported, category, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"Unknown verification category '{category}'. Supported categories: {string.Join(", ", VerifyCategories.All)}."))
        .ToHashSet(StringComparer.Ordinal);
    if (categories.Count == 0)
    {
        throw new ArgumentException("--categories requires at least one category.");
    }
    return categories;
}

// Starts a fire-and-forget update check against GitHub Releases (opt-out via
// --no-update-check or GHPMV_NO_UPDATE_CHECK). Never throws; sends no telemetry.
static Task<string?> StartUpdateCheck(bool disabled)
{
    if (disabled || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GHPMV_NO_UPDATE_CHECK")))
    {
        return Task.FromResult<string?>(null);
    }

    var current = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
    return UpdateChecker.CheckForNewerVersionAsync(current);
}

// Prints a one-line notice to stderr when the update check found a newer version.
static async Task NotifyUpdateAsync(Task<string?> updateCheck)
{
    var latest = await updateCheck;
    if (latest is not null)
    {
        Console.Error.WriteLine($"note: ghpmv {latest} is available: https://github.com/SIkebe/ghpmv/releases/latest (disable this check with --no-update-check or GHPMV_NO_UPDATE_CHECK=1)");
    }
}

// Writes the verify report to stdout as a human-readable table plus a summary line.
static void WriteVerifyReport(VerifyReport report, bool categoryScoped)
{
    if (report.Status == VerifyStatus.Match && report.Differences.Count == 0)
    {
        Console.WriteLine(categoryScoped
            ? "OK: the selected verification categories match the snapshot."
            : "OK: the target project matches the snapshot.");
    }

    if (report.Differences.Count > 0)
    {
        const string SeverityHeader = "SEVERITY";
        const string CategoryHeader = "CATEGORY";
        var severityWidth = Math.Max(SeverityHeader.Length, report.Differences.Max(d => d.Severity.ToString().Length));
        var categoryWidth = Math.Max(CategoryHeader.Length, report.Differences.Max(d => d.Category.Length));

        Console.WriteLine($"{SeverityHeader.PadRight(severityWidth)}  {CategoryHeader.PadRight(categoryWidth)}  MESSAGE");
        foreach (var difference in report.Differences)
        {
            Console.WriteLine($"{difference.Severity.ToString().PadRight(severityWidth)}  {difference.Category.PadRight(categoryWidth)}  {difference.Message}");
        }

        Console.WriteLine();
    }

    Console.WriteLine("CATEGORY STATUS");
    foreach (var category in report.Categories)
    {
        Console.WriteLine($"{category.Category}: {category.Status}");
    }

    Console.WriteLine();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"{report.ErrorCount} error(s), {report.WarningCount} warning(s), {report.InfoCount} info(s), {report.NotVerifiedCount} not verified. {report.Status}."));
}

static string FormatProjectImportOutcome(ProjectImportOutcome outcome) => outcome switch
{
    ProjectImportOutcome.Created => "created",
    ProjectImportOutcome.Updated => "updated",
    ProjectImportOutcome.Skipped => "skipped",
    _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unsupported project import outcome."),
};

using System.Globalization;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Snapshot;

namespace Ghpmv.Core.Export;

[Flags]
public enum ProjectExportSections
{
    None = 0,
    Fields = 1 << 0,
    Items = 1 << 1,
    StatusUpdates = 1 << 2,
    LinkedTeams = 1 << 3,
    Views = 1 << 4,
    All = Fields | Items | StatusUpdates | LinkedTeams | Views,
}

/// <summary>
/// Exports an organization project (Projects V2) into a <see cref="ProjectSnapshot"/> (M2).
/// Reads everything the GraphQL API exposes: project metadata, fields
/// (including select options, Issue Field metadata and iteration configuration), views,
/// workflows and all items (archived included) with their field values.
/// UI-only settings (view slice-by/field-sum/roadmap, workflow details) are
/// left null and filled in by the browser module (M6/M7).
/// </summary>
public sealed class ProjectExporter
{
    private const int FieldsPageSize = 50;
    private const int ItemsPageSize = 50;
    private const int StatusUpdatesPageSize = 50;
    private const int TeamsPageSize = 50;

    private readonly GitHubGraphQLClient _client;

    public ProjectExporter(GitHubGraphQLClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>Owner type of the source project(s): organization (default) or user.</summary>
    public ProjectOwnerType OwnerType { get; init; } = ProjectOwnerType.Organization;

    /// <summary>Invoked with a human-readable progress message at each export stage.</summary>
    public Action<string>? OnProgress { get; set; }

    /// <summary>
    /// Snapshot sections to export in addition to project metadata, Workflows, and linked
    /// repositories from the metadata query. Full exports include every section by default.
    /// </summary>
    public ProjectExportSections Sections { get; init; } = ProjectExportSections.All;

    /// <summary>
    /// Optional post-processing hook invoked with the GraphQL snapshot; returns the final
    /// snapshot. Used by the browser module (M6) to fill UI-only view settings without
    /// coupling the GraphQL export path to Playwright.
    /// </summary>
    public Func<ProjectSnapshot, CancellationToken, Task<ProjectSnapshot>>? PostExportAsync { get; set; }

    /// <summary>Exports the project identified by owner login and project number.</summary>
    public async Task<ProjectSnapshot> ExportAsync(string ownerLogin, int projectNumber, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerLogin);

        OnProgress?.Invoke($"Fetching project {ownerLogin}/#{projectNumber.ToString(CultureInfo.InvariantCulture)} metadata (views, workflows)...");
        var data = await _client.QueryAsync(MetadataQuery, new { login = ownerLogin, number = projectNumber }, cancellationToken).ConfigureAwait(false);

        var project = data.GetProperty(OwnerField).GetProperty("projectV2");
        if (project.ValueKind == JsonValueKind.Null)
        {
            throw new GitHubGraphQLException($"Project #{projectNumber.ToString(CultureInfo.InvariantCulture)} was not found in {OwnerDescription} '{ownerLogin}'.");
        }

        var projectInfo = ParseProjectInfo(project);
        var views = Sections.HasFlag(ProjectExportSections.Views)
            ? await FetchViewsAsync(
                project.GetProperty("views"),
                ownerLogin,
                projectNumber,
                cancellationToken).ConfigureAwait(false)
            : [];
        var workflows = ParseWorkflows(project.GetProperty("workflows"));
        var linkedRepositories = ParseLinkedRepositories(project.GetProperty("repositories"));
        OnProgress?.Invoke($"Fetched {views.Count} views and {workflows.Count} workflows.");

        var items = Sections.HasFlag(ProjectExportSections.Items)
            ? await FetchItemsAsync(ownerLogin, projectNumber, cancellationToken).ConfigureAwait(false)
            : [];
        var statusUpdates = Sections.HasFlag(ProjectExportSections.StatusUpdates)
            ? await FetchStatusUpdatesAsync(ownerLogin, projectNumber, cancellationToken).ConfigureAwait(false)
            : [];
        var fields = Sections.HasFlag(ProjectExportSections.Fields)
            ? await FetchApiFieldsAsync(ownerLogin, projectNumber, cancellationToken).ConfigureAwait(false)
            : [];
        var linkedTeams = OwnerType == ProjectOwnerType.Organization
            && Sections.HasFlag(ProjectExportSections.LinkedTeams)
                ? await FetchLinkedTeamsAsync(ownerLogin, projectNumber, cancellationToken).ConfigureAwait(false)
                : [];

        OnProgress?.Invoke(string.Create(
            CultureInfo.InvariantCulture,
            $"Fetched {fields.Count} fields, {items.Count} items, and {statusUpdates.Count} status updates."));

        var snapshot = new ProjectSnapshot
        {
            SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
            Project = projectInfo,
            Source = new Ghpmv.Core.Import.MigrationProjectIdentity
            {
                Owner = ownerLogin,
                Host = _client.EndpointHost,
                OwnerType = OwnerType.ToString().ToLowerInvariant(),
                Number = projectNumber,
                Title = projectInfo.Title,
            },
            Fields = fields,
            Views = views,
            Workflows = workflows,
            Items = items,
            StatusUpdates = statusUpdates,
            // Collaborators stay null in the API-only path: the GraphQL API has no
            // read field for project collaborators. The browser post-export hook can
            // populate explicit collaborators from Settings → Manage access.
            Collaborators = null,
            LinkedRepositories = linkedRepositories,
            LinkedTeams = linkedTeams,
        };

        if (PostExportAsync is not null)
        {
            snapshot = await PostExportAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }

        return snapshot;
    }

    private async Task<List<FieldSnapshot>> FetchApiFieldsAsync(
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        List<JsonElement> fieldNodes;
        try
        {
            fieldNodes = await FetchFieldNodesAsync(ownerLogin, projectNumber, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubGraphQLException exception) when (!exception.IsRateLimitExhausted)
        {
            throw new GitHubGraphQLException(
                "GitHub's Projects API could not enumerate this project's fields. " +
                "No snapshot was written because field completeness cannot be guaranteed.",
                exception)
            {
                ErrorsJson = exception.ErrorsJson,
                ErrorType = exception.ErrorType,
                StatusCode = exception.StatusCode,
                RequestId = exception.RequestId,
                FailureReason = exception.FailureReason,
                GraphQlErrors = exception.GraphQlErrors,
                OperationKind = exception.OperationKind,
                RetryCount = exception.RetryCount,
            };
        }

        var fields = ParseFields(fieldNodes);
        if (OwnerType == ProjectOwnerType.User && fields.Any(field => field.IssueField is not null))
        {
            throw new GitHubGraphQLException(
                "A user-owned Project unexpectedly contained organization Issue Fields.");
        }

        return fields;
    }

    /// <summary>Lists the owner's projects (number, title, closed state) for bulk export.</summary>
    public async Task<IReadOnlyList<ProjectListEntry>> ListProjectsAsync(string ownerLogin, bool includeClosed = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerLogin);

        var entries = new List<ProjectListEntry>();
        await foreach (var node in _client.QueryPaginatedAsync(
            ListProjectsQuery,
            new { login = ownerLogin, first = 50 },
            OwnerField + ".projectsV2",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var closed = node.GetProperty("closed").GetBoolean();
            if (closed && !includeClosed)
            {
                continue;
            }

            entries.Add(new ProjectListEntry(
                node.GetProperty("number").GetInt32(),
                node.GetProperty("title").GetString() ?? string.Empty,
                closed));
        }

        return entries;
    }

    private string OwnerField => OwnerType == ProjectOwnerType.User ? "user" : "organization";

    private string OwnerDescription => OwnerType == ProjectOwnerType.User ? "user" : "organization";

    private async Task<List<ItemSnapshot>> FetchItemsAsync(
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        var items = new List<ItemSnapshot>();
        await foreach (var node in _client.QueryPaginatedAsync(
            ItemsQuery,
            new { login = ownerLogin, number = projectNumber, first = ItemsPageSize },
            OwnerField + ".projectV2.items",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            items.Add(ParseItem(node, position: items.Count));
        }

        return items;
    }

    private async Task<List<StatusUpdateSnapshot>> FetchStatusUpdatesAsync(
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        var statusUpdates = new List<StatusUpdateSnapshot>();
        await foreach (var node in _client.QueryPaginatedAsync(
            StatusUpdatesQuery,
            new { login = ownerLogin, number = projectNumber, first = StatusUpdatesPageSize },
            OwnerField + ".projectV2.statusUpdates",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            statusUpdates.Add(new StatusUpdateSnapshot
            {
                Body = node.GetProperty("body").GetString() ?? string.Empty,
                Status = GetOptionalString(node, "status"),
                StartDate = GetOptionalString(node, "startDate"),
                TargetDate = GetOptionalString(node, "targetDate"),
                Creator = node.TryGetProperty("creator", out var creator)
                    && creator.ValueKind == JsonValueKind.Object
                    ? GetOptionalString(creator, "login")
                    : null,
                CreatedAt = node.GetProperty("createdAt").GetString() ?? string.Empty,
                UpdatedAt = node.GetProperty("updatedAt").GetString() ?? string.Empty,
            });
        }

        return statusUpdates;
    }

    private async Task<List<JsonElement>> FetchFieldNodesAsync(
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        var nodes = new List<JsonElement>();
        await foreach (var node in _client.QueryPaginatedAsync(
            FieldsQuery,
            new { login = ownerLogin, number = projectNumber, first = FieldsPageSize },
            OwnerField + ".projectV2.fields",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            nodes.Add(node);
        }

        return nodes;
    }

    private async Task<List<ViewSnapshot>> FetchViewsAsync(
        JsonElement initialConnection,
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        var views = ParseViews(initialConnection);
        var connection = initialConnection;
        while (TryGetNextPageCursor(connection, out var after))
        {
            var data = await _client.QueryAsync(
                ViewsPageQuery,
                new { login = ownerLogin, number = projectNumber, first = 50, after },
                cancellationToken).ConfigureAwait(false);
            connection = data.GetProperty(OwnerField).GetProperty("projectV2").GetProperty("views");
            views.AddRange(ParseViews(connection));
        }

        return views;
    }

    private async Task<List<LinkedTeamSnapshot>> FetchLinkedTeamsAsync(
        string ownerLogin,
        int projectNumber,
        CancellationToken cancellationToken)
    {
        var teams = new List<LinkedTeamSnapshot>();
        await foreach (var node in _client.QueryPaginatedAsync(
            TeamsQuery,
            new { login = ownerLogin, number = projectNumber, first = TeamsPageSize },
            "organization.projectV2.teams",
            cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var organization = node.GetProperty("organization").GetProperty("login").GetString() ?? string.Empty;
            var slug = node.GetProperty("slug").GetString() ?? string.Empty;
            if (organization.Length == 0 || slug.Length == 0)
            {
                throw new GitHubGraphQLException("A linked Team was returned without its organization login or slug.");
            }

            teams.Add(new LinkedTeamSnapshot
            {
                Organization = organization,
                Slug = slug,
                Name = node.GetProperty("name").GetString() ?? string.Empty,
            });
        }

        return teams;
    }

    private static ProjectInfoSnapshot ParseProjectInfo(JsonElement project) => new()
    {
        Title = project.GetProperty("title").GetString() ?? string.Empty,
        ShortDescription = GetOptionalString(project, "shortDescription"),
        Readme = GetOptionalString(project, "readme"),
        Public = project.GetProperty("public").GetBoolean(),
        Closed = project.GetProperty("closed").GetBoolean(),
        Template = project.GetProperty("template").GetBoolean(),
    };

    private static List<FieldSnapshot> ParseFields(IReadOnlyList<JsonElement> fieldNodes)
    {
        var fields = new List<FieldSnapshot>();
        var identities = new HashSet<(string Name, bool IsIssueField)>();
        foreach (var node in fieldNodes)
        {
            var name = node.GetProperty("name").GetString() ?? string.Empty;
            var dataType = node.GetProperty("dataType").GetString() ?? string.Empty;
            var isIssueField = node.GetProperty("isIssueField").GetBoolean();
            if (!identities.Add((name, isIssueField)))
            {
                throw new GitHubGraphQLException(
                    $"The Project field connection contained duplicate field identity '{name}' " +
                    $"({(isIssueField ? "linked" : "ordinary")}).");
            }

            if (isIssueField)
            {
                if (!node.TryGetProperty("issueField", out var issueFieldNode)
                    || issueFieldNode.ValueKind != JsonValueKind.Object)
                {
                    throw new GitHubGraphQLException(
                        $"Project field '{name}' was marked as an Issue Field, but its Issue Field definition was unavailable.");
                }

                var issueField = ParseIssueField(issueFieldNode);
                if (!string.Equals(name, issueField.Name, StringComparison.Ordinal)
                    || !string.Equals(dataType, issueField.DataType, StringComparison.Ordinal))
                {
                    throw new GitHubGraphQLException(
                        $"Project field '{name}' ({dataType}) did not match its linked Issue Field " +
                        $"'{issueField.Name}' ({issueField.DataType}).");
                }

                fields.Add(BuildIssueFieldSnapshot(issueField));
                continue;
            }

            fields.Add(new FieldSnapshot
            {
                Name = name,
                DataType = dataType,
                Options = TryGetSelectOptions(node),
                IterationConfiguration = node.TryGetProperty("configuration", out var configuration) && configuration.ValueKind == JsonValueKind.Object
                    ? ParseIterationConfiguration(configuration)
                    : null,
            });
        }

        return fields;
    }

    private static List<SingleSelectOptionSnapshot>? TryGetSelectOptions(JsonElement node)
    {
        if (node.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            return ParseSingleSelectOptions(options);
        }

        return node.TryGetProperty("multiSelectOptions", out options) && options.ValueKind == JsonValueKind.Array
            ? ParseSingleSelectOptions(options)
            : null;
    }

    private static FieldSnapshot BuildIssueFieldSnapshot(IssueFieldDefinition issueField) => new()
    {
        Name = issueField.Name,
        DataType = issueField.DataType,
        Options = issueField.Options,
        IssueField = new IssueFieldConfigurationSnapshot
        {
            Description = issueField.Description,
            Visibility = issueField.Visibility,
        },
    };

    private static IssueFieldDefinition ParseIssueField(JsonElement node)
    {
        var options = node.TryGetProperty("options", out var optionNodes)
            && optionNodes.ValueKind == JsonValueKind.Array
            ? ParseSingleSelectOptions(optionNodes)
            : null;
        return new IssueFieldDefinition(
            node.GetProperty("name").GetString() ?? string.Empty,
            node.GetProperty("dataType").GetString() ?? string.Empty,
            GetOptionalString(node, "description"),
            node.GetProperty("visibility").GetString() ?? string.Empty,
            options);
    }

    private static List<SingleSelectOptionSnapshot> ParseSingleSelectOptions(JsonElement options)
    {
        var result = new List<SingleSelectOptionSnapshot>();
        foreach (var option in options.EnumerateArray())
        {
            result.Add(new SingleSelectOptionSnapshot
            {
                Id = option.GetProperty("id").GetString() ?? string.Empty,
                Name = option.GetProperty("name").GetString() ?? string.Empty,
                Color = option.GetProperty("color").GetString() ?? string.Empty,
                Description = GetOptionalString(option, "description"),
            });
        }

        return result;
    }

    internal static IterationConfigurationSnapshot ParseIterationConfiguration(JsonElement configuration) => new()
    {
        Duration = configuration.GetProperty("duration").GetInt32(),
        StartDay = configuration.GetProperty("startDay").GetInt32(),
        Iterations = ParseIterations(configuration.GetProperty("iterations")),
        CompletedIterations = ParseIterations(configuration.GetProperty("completedIterations")),
    };

    private static List<IterationSnapshot> ParseIterations(JsonElement iterations)
    {
        var result = new List<IterationSnapshot>();
        foreach (var iteration in iterations.EnumerateArray())
        {
            result.Add(new IterationSnapshot
            {
                Id = iteration.GetProperty("id").GetString() ?? string.Empty,
                Title = iteration.GetProperty("title").GetString() ?? string.Empty,
                StartDate = iteration.GetProperty("startDate").GetString() ?? string.Empty,
                Duration = iteration.GetProperty("duration").GetInt32(),
            });
        }

        return result;
    }

    private static List<ViewSnapshot> ParseViews(JsonElement connection)
    {
        var views = new List<ViewSnapshot>();
        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            views.Add(new ViewSnapshot
            {
                Number = node.GetProperty("number").GetInt32(),
                TabPosition = null,
                Name = node.GetProperty("name").GetString() ?? string.Empty,
                Layout = node.GetProperty("layout").GetString() ?? string.Empty,
                Filter = GetOptionalString(node, "filter"),
                GroupByFields = ParseFieldNameConnection(node, "groupByFields"),
                SortByFields = ParseSortByFields(node),
                VerticalGroupByFields = ParseFieldNameConnection(node, "verticalGroupByFields"),
                VisibleFields = ParseVisibleFields(node),
            });
        }

        return views;
    }

    private static bool TryGetNextPageCursor(JsonElement connection, out string after)
    {
        after = string.Empty;
        if (!connection.TryGetProperty("pageInfo", out var pageInfo)
            || !pageInfo.GetProperty("hasNextPage").GetBoolean())
        {
            return false;
        }

        after = pageInfo.GetProperty("endCursor").GetString()
            ?? throw new GitHubGraphQLException("The View connection reported another page without an end cursor.");
        return true;
    }

    private static List<string> ParseVisibleFields(JsonElement view)
        => ParseFieldNameConnection(view.GetProperty("configuration"), "visibleFields");

    private static List<string> ParseFieldNameConnection(JsonElement view, string propertyName)
    {
        var names = new List<string>();
        if (!view.TryGetProperty(propertyName, out var connection) || connection.ValueKind != JsonValueKind.Object)
        {
            return names;
        }

        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            if (node.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                names.Add(name.GetString()!);
            }
        }

        return names;
    }

    private static List<SortByFieldSnapshot> ParseSortByFields(JsonElement view)
    {
        var result = new List<SortByFieldSnapshot>();
        if (!view.TryGetProperty("sortByFields", out var connection) || connection.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            result.Add(new SortByFieldSnapshot
            {
                Field = node.GetProperty("field").GetProperty("name").GetString() ?? string.Empty,
                Direction = node.GetProperty("direction").GetString() ?? string.Empty,
            });
        }

        return result;
    }

    private static List<string> ParseLinkedRepositories(JsonElement connection)
    {
        var repositories = new List<string>();
        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            if (node.TryGetProperty("nameWithOwner", out var name) && name.ValueKind == JsonValueKind.String)
            {
                repositories.Add(name.GetString()!);
            }
        }

        return repositories;
    }

    private static List<WorkflowSnapshot> ParseWorkflows(JsonElement connection)
    {
        var workflows = new List<WorkflowSnapshot>();
        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            workflows.Add(new WorkflowSnapshot
            {
                Number = node.GetProperty("number").GetInt32(),
                Name = node.GetProperty("name").GetString() ?? string.Empty,
                Enabled = node.GetProperty("enabled").GetBoolean(),
            });
        }

        return workflows;
    }

    private static ItemSnapshot ParseItem(JsonElement node, int position)
    {
        var type = node.GetProperty("type").GetString() ?? string.Empty;
        var content = node.GetProperty("content");

        string? repository = null;
        int? number = null;
        DraftIssueSnapshot? draft = null;

        if (content.ValueKind == JsonValueKind.Object)
        {
            if (content.TryGetProperty("repository", out var repositoryElement) && repositoryElement.ValueKind == JsonValueKind.Object)
            {
                repository = repositoryElement.GetProperty("nameWithOwner").GetString();
                number = content.GetProperty("number").GetInt32();
            }
            else if (content.TryGetProperty("title", out var draftTitle))
            {
                draft = new DraftIssueSnapshot
                {
                    Title = draftTitle.GetString() ?? string.Empty,
                    Body = GetOptionalString(content, "body"),
                    Creator = content.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object
                        ? GetOptionalString(creator, "login")
                        : null,
                    CreatedAt = GetOptionalString(content, "createdAt"),
                    Assignees = ParseAssignees(content),
                };
            }
        }

        return new ItemSnapshot
        {
            Type = type,
            Position = position,
            IsArchived = node.GetProperty("isArchived").GetBoolean(),
            Repository = repository,
            Number = number,
            Draft = draft,
            FieldValues = ParseFieldValues(node.GetProperty("fieldValues")),
        };
    }

    private static List<string> ParseAssignees(JsonElement content)
    {
        var assignees = new List<string>();
        if (!content.TryGetProperty("assignees", out var connection) || connection.ValueKind != JsonValueKind.Object)
        {
            return assignees;
        }

        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            if (node.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String)
            {
                assignees.Add(login.GetString()!);
            }
        }

        return assignees;
    }

    private static List<FieldValueSnapshot> ParseFieldValues(JsonElement connection)
    {
        var values = new List<FieldValueSnapshot>();
        foreach (var node in connection.GetProperty("nodes").EnumerateArray())
        {
            var typeName = node.GetProperty("__typename").GetString();
            if (typeName is not ("ProjectV2ItemFieldTextValue"
                or "ProjectV2ItemFieldNumberValue"
                or "ProjectV2ItemFieldDateValue"
                or "ProjectV2ItemFieldSingleSelectValue"
                or "ProjectV2ItemFieldMultiSelectValue"
                or "ProjectV2ItemFieldIterationValue"
                or "ProjectV2ItemIssueFieldValue"))
            {
                continue;
            }

            var fieldName = node.GetProperty("field").GetProperty("name").GetString() ?? string.Empty;
            if (typeName == "ProjectV2ItemIssueFieldValue")
            {
                if (node.GetProperty("issueFieldValue") is not { ValueKind: JsonValueKind.Object } issueFieldValue)
                {
                    continue;
                }

                var issueValueType = issueFieldValue.GetProperty("__typename").GetString();
                var issueValue = issueValueType switch
                {
                    "IssueFieldTextValue" => new FieldValueSnapshot
                    {
                        FieldName = fieldName,
                        Text = GetOptionalString(issueFieldValue, "value"),
                    },
                    "IssueFieldNumberValue" => new FieldValueSnapshot
                    {
                        FieldName = fieldName,
                        Number = issueFieldValue.GetProperty("value").ValueKind == JsonValueKind.Number
                            ? issueFieldValue.GetProperty("value").GetDouble()
                            : null,
                    },
                    "IssueFieldDateValue" => new FieldValueSnapshot
                    {
                        FieldName = fieldName,
                        Date = GetOptionalString(issueFieldValue, "value"),
                    },
                    "IssueFieldSingleSelectValue" => new FieldValueSnapshot
                    {
                        FieldName = fieldName,
                        SingleSelectOptionName = GetOptionalString(issueFieldValue, "name"),
                    },
                    "IssueFieldMultiSelectValue" => new FieldValueSnapshot
                    {
                        FieldName = fieldName,
                        MultiSelectOptionNames =
                        [
                            .. issueFieldValue.GetProperty("options").EnumerateArray()
                                .Select(option => option.GetProperty("name").GetString() ?? string.Empty),
                        ],
                    },
                    _ => null,
                };
                if (issueValue is not null)
                {
                    values.Add(issueValue with { IsIssueField = true });
                }

                continue;
            }

            values.Add(typeName switch
            {
                "ProjectV2ItemFieldTextValue" => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    Text = GetOptionalString(node, "text"),
                },
                "ProjectV2ItemFieldNumberValue" => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    Number = node.GetProperty("number").ValueKind == JsonValueKind.Number ? node.GetProperty("number").GetDouble() : null,
                },
                "ProjectV2ItemFieldDateValue" => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    Date = GetOptionalString(node, "date"),
                },
                "ProjectV2ItemFieldSingleSelectValue" => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    SingleSelectOptionName = GetOptionalString(node, "name"),
                },
                "ProjectV2ItemFieldMultiSelectValue" => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    MultiSelectOptionNames =
                    [
                        .. node.GetProperty("options").EnumerateArray()
                            .Select(option => option.GetProperty("name").GetString() ?? string.Empty),
                    ],
                },
                _ => new FieldValueSnapshot
                {
                    FieldName = fieldName,
                    IsIssueField = false,
                    IterationTitle = GetOptionalString(node, "title"),
                },
            });
        }

        return values;
    }

    private sealed record IssueFieldDefinition(
        string Name,
        string DataType,
        string? Description,
        string Visibility,
        IReadOnlyList<SingleSelectOptionSnapshot>? Options);

    private static string? GetOptionalString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private string MetadataQuery => MetadataQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private string ItemsQuery => ItemsQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private string FieldsQuery => FieldsQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private string ViewsPageQuery => ViewsPageQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private string StatusUpdatesQuery => StatusUpdatesQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private const string TeamsQuery =
        """
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          organization(login: $login) {
            projectV2(number: $number) {
              teams(first: $first, after: $after) {
                nodes {
                  name
                  slug
                  organization { login }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private string ListProjectsQuery => ListProjectsQueryTemplate.Replace("__OWNER__", OwnerField, StringComparison.Ordinal);

    private const string ListProjectsQueryTemplate =
        """
        query($login: String!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectsV2(first: $first, after: $after) {
              nodes { number title closed }
              pageInfo { hasNextPage endCursor }
            }
          }
        }
        """;

    private const string MetadataQueryTemplate =
        """
        query($login: String!, $number: Int!) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              title
              shortDescription
              readme
              public
              closed
              template
              views(first: 50, orderBy: { field: POSITION, direction: ASC }) {
                nodes {
                  number
                  name
                  layout
                  filter
                  groupByFields(first: 10) { nodes { ... on ProjectV2FieldCommon { name } } }
                  verticalGroupByFields(first: 10) { nodes { ... on ProjectV2FieldCommon { name } } }
                  sortByFields(first: 10) { nodes { direction field { ... on ProjectV2FieldCommon { name } } } }
                  configuration {
                    visibleFields(first: 50) { nodes { ... on ProjectV2FieldCommon { name } } }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
              workflows(first: 50) {
                nodes { number name enabled }
              }
              repositories(first: 100) {
                nodes { nameWithOwner }
              }
            }
          }
        }
        """;

    private const string ViewsPageQueryTemplate =
        """
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              views(first: $first, after: $after, orderBy: { field: POSITION, direction: ASC }) {
                nodes {
                  number
                  name
                  layout
                  filter
                  groupByFields(first: 10) { nodes { ... on ProjectV2FieldCommon { name } } }
                  verticalGroupByFields(first: 10) { nodes { ... on ProjectV2FieldCommon { name } } }
                  sortByFields(first: 10) { nodes { direction field { ... on ProjectV2FieldCommon { name } } } }
                  configuration {
                    visibleFields(first: 50) { nodes { ... on ProjectV2FieldCommon { name } } }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private const string FieldsQueryTemplate =
        """
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              fields(first: $first, after: $after) {
                nodes {
                  __typename
                  ... on ProjectV2FieldCommon { id name dataType isIssueField }
                  ... on ProjectV2Field {
                    issueField {
                      __typename
                      ...IssueFieldDetails
                      ... on IssueFieldSingleSelect { options { id name color description } }
                      ... on IssueFieldMultiSelect { options { id name color description } }
                    }
                  }
                  ... on ProjectV2SingleSelectField {
                    options { id name color description }
                    issueField {
                      __typename
                      ...IssueFieldDetails
                      ... on IssueFieldSingleSelect { options { id name color description } }
                    }
                  }
                  ... on ProjectV2MultiSelectField {
                    multiSelectOptions { id name color description }
                    issueField {
                      __typename
                      ...IssueFieldDetails
                      ... on IssueFieldMultiSelect { options { id name color description } }
                    }
                  }
                  ... on ProjectV2IterationField {
                    configuration {
                      duration
                      startDay
                      iterations { id title startDate duration }
                      completedIterations { id title startDate duration }
                    }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        fragment IssueFieldDetails on IssueFieldCommon {
          name
          dataType
          description
          visibility
        }
        """;

    private const string StatusUpdatesQueryTemplate =
        """
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              statusUpdates(first: $first, after: $after, orderBy: { field: CREATED_AT, direction: DESC }) {
                nodes {
                  body
                  status
                  startDate
                  targetDate
                  creator { login }
                  createdAt
                  updatedAt
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private const string ItemsQueryTemplate =
        """
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              items(first: $first, after: $after, archivedStates: [ARCHIVED, NOT_ARCHIVED]) {
                nodes {
                  type
                  isArchived
                  content {
                    ... on Issue { number repository { nameWithOwner } }
                    ... on PullRequest { number repository { nameWithOwner } }
                    ... on DraftIssue { title body createdAt creator { login } assignees(first: 20) { nodes { login } } }
                  }
                  fieldValues(first: 50) {
                    nodes {
                      __typename
                      ... on ProjectV2ItemFieldTextValue { text field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemFieldNumberValue { number field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemFieldDateValue { date field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemFieldSingleSelectValue { name field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemFieldMultiSelectValue { options { name } field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemFieldIterationValue { title field { ... on ProjectV2FieldCommon { name } } }
                      ... on ProjectV2ItemIssueFieldValue {
                        field { ... on ProjectV2FieldCommon { name } }
                        issueFieldValue {
                          __typename
                          ... on IssueFieldTextValue { value }
                          ... on IssueFieldNumberValue { value }
                          ... on IssueFieldDateValue { value }
                          ... on IssueFieldSingleSelectValue { name }
                          ... on IssueFieldMultiSelectValue { options { name } }
                        }
                      }
                    }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;
}

/// <summary>A project listed by <see cref="ProjectExporter.ListProjectsAsync"/>.</summary>
public sealed record ProjectListEntry(int Number, string Title, bool Closed);

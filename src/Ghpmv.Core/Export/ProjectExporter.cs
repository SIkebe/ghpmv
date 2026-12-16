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
            ? await FetchViewsAsync(project, cancellationToken).ConfigureAwait(false)
            : [];
        var workflows = ParseWorkflows(await FetchNodesAsync(
            project, "ProjectV2", "workflows", 50, "number name enabled", cancellationToken).ConfigureAwait(false));
        var linkedRepositories = ReadStrings(await FetchNodesAsync(
            project, "ProjectV2", "repositories", 100, "nameWithOwner", cancellationToken).ConfigureAwait(false), "nameWithOwner");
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
            items.Add(await ParseItemAsync(node, items.Count, cancellationToken).ConfigureAwait(false));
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

    private async Task<List<JsonElement>> FetchNodesAsync(
        JsonElement parent,
        string parentType,
        string name,
        int first,
        string selection,
        CancellationToken cancellationToken)
    {
        var container = parent;
        if (name == "visibleFields" && !parent.TryGetProperty("configuration", out container))
        {
            throw new GitHubGraphQLException("Missing View configuration for visibleFields.");
        }

        if (container.ValueKind != JsonValueKind.Object || !container.TryGetProperty(name, out var connection))
        {
            throw new GitHubGraphQLException($"Missing {parentType}.{name} connection.");
        }

        // Layouts without grouping or sorting may return null for these nullable connections.
        if (connection.ValueKind == JsonValueKind.Null && name is "groupByFields" or "verticalGroupByFields" or "sortByFields")
        {
            return [];
        }

        if (connection.ValueKind != JsonValueKind.Object
            || !connection.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array
            || !connection.TryGetProperty("pageInfo", out var info) || info.ValueKind != JsonValueKind.Object
            || !info.TryGetProperty("hasNextPage", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new GitHubGraphQLException($"Invalid nodes or pageInfo for {parentType}.{name}.");
        }

        var result = new List<JsonElement>(nodes.GetArrayLength());
        var seen = more.GetBoolean() ? new HashSet<string>(
            name is "repositories" or "assignees" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) : null;
        foreach (var node in nodes.EnumerateArray())
        {
            AddNode(node);
        }

        if (!more.GetBoolean())
        {
            return result;
        }

        var after = GetOptionalString(info, "endCursor");
        var id = GetOptionalString(parent, "id");
        if (string.IsNullOrWhiteSpace(after) || string.IsNullOrWhiteSpace(id))
        {
            throw new GitHubGraphQLException($"Cannot continue {parentType}.{name} without an endCursor and parent ID.");
        }

        var order = name == "views" ? ", orderBy: { field: POSITION, direction: ASC }" : "";
        var field = $$"""
            {{name}}(first: $first, after: $after{{order}}) {
              nodes { {{selection}} }
              pageInfo { hasNextPage endCursor }
            }
            """;
        var path = "node." + name;
        if (name == "visibleFields")
        {
            field = "configuration { " + field + " }";
            path = "node.configuration.visibleFields";
        }

        var query = $$"""
            query($id: ID!, $first: Int!, $after: String) {
              node(id: $id) {
                ... on {{parentType}} { {{field}} }
              }
            }
            """;
        await foreach (var node in _client.QueryPaginatedAsync(
            query, new { id, first, after }, path, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            AddNode(node);
        }

        return result;

        void AddNode(JsonElement node)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                throw new GitHubGraphQLException($"Invalid node in {parentType}.{name}.");
            }

            // Unsupported field value union members only select __typename and are not exported.
            if (seen is not null && (name != "fieldValues" || node.TryGetProperty("field", out _)))
            {
                var key = name switch
                {
                    "views" or "workflows" => node.TryGetProperty("number", out var number)
                        && number.ValueKind == JsonValueKind.Number ? number.GetRawText() : null,
                    "repositories" => GetOptionalString(node, "nameWithOwner"),
                    "assignees" => GetOptionalString(node, "login"),
                    "fieldValues" or "sortByFields" => node.TryGetProperty("field", out var fieldNode)
                        && fieldNode.ValueKind == JsonValueKind.Object ? GetOptionalString(fieldNode, "id") : null,
                    _ => GetOptionalString(node, "id"),
                };
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                {
                    throw new GitHubGraphQLException($"Missing or duplicate identity in {parentType}.{name}.");
                }
            }

            result.Add(node);
        }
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

    private async Task<List<ViewSnapshot>> FetchViewsAsync(JsonElement project, CancellationToken cancellationToken)
    {
        var views = new List<ViewSnapshot>();
        var nodes = await FetchNodesAsync(project, "ProjectV2", "views", 50, ViewSelection, cancellationToken).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            async Task<List<string>> FieldNamesAsync(string name, int first) =>
                ReadStrings(await FetchNodesAsync(node, "ProjectV2View", name, first,
                    FieldSelection, cancellationToken).ConfigureAwait(false), "name");

            views.Add(new ViewSnapshot
            {
                Number = node.GetProperty("number").GetInt32(),
                TabPosition = null,
                Name = node.GetProperty("name").GetString() ?? string.Empty,
                Layout = node.GetProperty("layout").GetString() ?? string.Empty,
                Filter = GetOptionalString(node, "filter"),
                GroupByFields = await FieldNamesAsync("groupByFields", 10).ConfigureAwait(false),
                SortByFields = ParseSortByFields(await FetchNodesAsync(node, "ProjectV2View", "sortByFields",
                    10, SortSelection, cancellationToken).ConfigureAwait(false)),
                VerticalGroupByFields = await FieldNamesAsync("verticalGroupByFields", 10).ConfigureAwait(false),
                VisibleFields = await FieldNamesAsync("visibleFields", 50).ConfigureAwait(false),
            });
        }

        return views;
    }

    private static List<string> ReadStrings(List<JsonElement> nodes, string propertyName)
    {
        var names = new List<string>(nodes.Count);
        foreach (var node in nodes)
        {
            names.Add(GetOptionalString(node, propertyName)
                ?? throw new GitHubGraphQLException($"Missing {propertyName} in Project connection."));
        }

        return names;
    }

    private static List<SortByFieldSnapshot> ParseSortByFields(List<JsonElement> nodes)
    {
        var result = new List<SortByFieldSnapshot>();
        foreach (var node in nodes)
        {
            result.Add(new SortByFieldSnapshot
            {
                Field = node.GetProperty("field").GetProperty("name").GetString() ?? string.Empty,
                Direction = node.GetProperty("direction").GetString() ?? string.Empty,
            });
        }

        return result;
    }

    private static List<WorkflowSnapshot> ParseWorkflows(List<JsonElement> nodes)
    {
        var workflows = new List<WorkflowSnapshot>();
        foreach (var node in nodes)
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

    private async Task<ItemSnapshot> ParseItemAsync(JsonElement node, int position, CancellationToken cancellationToken)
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
                    Assignees = ReadStrings(await FetchNodesAsync(content, "DraftIssue", "assignees",
                        20, "login", cancellationToken).ConfigureAwait(false), "login"),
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
            FieldValues = ParseFieldValues(await FetchNodesAsync(node, "ProjectV2Item", "fieldValues",
                50, FieldValueSelection, cancellationToken).ConfigureAwait(false)),
        };
    }

    private static List<FieldValueSnapshot> ParseFieldValues(List<JsonElement> nodes)
    {
        var values = new List<FieldValueSnapshot>();
        foreach (var node in nodes)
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
                        Number = issueFieldValue.GetProperty("numberValue").ValueKind == JsonValueKind.Number
                            ? issueFieldValue.GetProperty("numberValue").GetDouble()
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

    private const string FieldSelection = "... on ProjectV2FieldCommon { id name }";
    private const string SortSelection = $$"""direction field { {{FieldSelection}} }""";
    private const string ViewSelection =
        $$"""
        id number name layout filter
        groupByFields(first: 10) { nodes { {{FieldSelection}} } pageInfo { hasNextPage endCursor } }
        verticalGroupByFields(first: 10) { nodes { {{FieldSelection}} } pageInfo { hasNextPage endCursor } }
        sortByFields(first: 10) { nodes { {{SortSelection}} } pageInfo { hasNextPage endCursor } }
        configuration {
          visibleFields(first: 50) { nodes { {{FieldSelection}} } pageInfo { hasNextPage endCursor } }
        }
        """;

    private const string MetadataQueryTemplate =
        $$"""
        query($login: String!, $number: Int!) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              id
              title
              shortDescription
              readme
              public
              closed
              template
              views(first: 50, orderBy: { field: POSITION, direction: ASC }) {
                nodes { {{ViewSelection}} }
                pageInfo { hasNextPage endCursor }
              }
              workflows(first: 50) {
                nodes { number name enabled }
                pageInfo { hasNextPage endCursor }
              }
              repositories(first: 100) {
                nodes { nameWithOwner }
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
        $$"""
        query($login: String!, $number: Int!, $first: Int!, $after: String) {
          __OWNER__(login: $login) {
            projectV2(number: $number) {
              items(first: $first, after: $after, archivedStates: [ARCHIVED, NOT_ARCHIVED]) {
                nodes {
                  id
                  type
                  isArchived
                  content {
                    ... on Issue { number repository { nameWithOwner } }
                    ... on PullRequest { number repository { nameWithOwner } }
                    ... on DraftIssue {
                      id title body createdAt creator { login }
                      assignees(first: 20) { nodes { login } pageInfo { hasNextPage endCursor } }
                    }
                  }
                  fieldValues(first: 50) {
                    nodes { {{FieldValueSelection}} }
                    pageInfo { hasNextPage endCursor }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private const string FieldValueSelection =
        $$"""
        __typename
        ... on ProjectV2ItemFieldTextValue { text field { {{FieldSelection}} } }
        ... on ProjectV2ItemFieldNumberValue { number field { {{FieldSelection}} } }
        ... on ProjectV2ItemFieldDateValue { date field { {{FieldSelection}} } }
        ... on ProjectV2ItemFieldSingleSelectValue { name field { {{FieldSelection}} } }
        ... on ProjectV2ItemFieldMultiSelectValue { options { name } field { {{FieldSelection}} } }
        ... on ProjectV2ItemFieldIterationValue { title field { {{FieldSelection}} } }
        ... on ProjectV2ItemIssueFieldValue {
          field { {{FieldSelection}} }
          issueFieldValue {
            __typename
            ... on IssueFieldTextValue { value }
            ... on IssueFieldNumberValue { numberValue: value }
            ... on IssueFieldDateValue { value }
            ... on IssueFieldSingleSelectValue { name }
            ... on IssueFieldMultiSelectValue { options { name } }
          }
        }
        """;
}

/// <summary>A project listed by <see cref="ProjectExporter.ListProjectsAsync"/>.</summary>
public sealed record ProjectListEntry(int Number, string Title, bool Closed);

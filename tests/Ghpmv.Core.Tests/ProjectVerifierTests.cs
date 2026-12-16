using System.Net;
using System.Text;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;
using Ghpmv.Core.Verify;

namespace Ghpmv.Core.Tests;

/// <summary>
/// Pure-logic tests for <see cref="ProjectVerifier.Compare"/> (M5): snapshot-to-snapshot
/// comparison without any API access. Covers the match case, field/option/iteration and
/// item value drifts, view/workflow warnings and the draft attribution note handling.
/// </summary>
public class ProjectVerifierTests
{
    // ----- snapshot builders -----

    private static ProjectSnapshot BuildSnapshot() => new()
    {
        SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
        StatusUpdates = [],
        Project = new ProjectInfoSnapshot
        {
            Title = "Fixture",
            ShortDescription = "desc",
            Readme = "# Readme",
            Public = false,
            Closed = false,
            Template = false,
        },
        Fields =
        [
            new FieldSnapshot { Name = "Title", DataType = "TITLE" },
            new FieldSnapshot
            {
                Name = "Status",
                DataType = "SINGLE_SELECT",
                Options =
                [
                    Option("1", "Todo", "GRAY"),
                    Option("2", "In Progress", "YELLOW"),
                    Option("3", "Done", "GREEN"),
                ],
                DefaultValue = new FieldDefaultValueSnapshot { SingleSelectOptionName = "In Progress" },
            },
            new FieldSnapshot
            {
                Name = "Estimate",
                DataType = "NUMBER",
                DefaultValue = new FieldDefaultValueSnapshot { Number = -5 },
            },
            new FieldSnapshot
            {
                Name = "Notes",
                DataType = "TEXT",
                DefaultValue = new FieldDefaultValueSnapshot { Text = "既定 🚀" },
            },
            new FieldSnapshot
            {
                Name = "Sprint",
                DataType = "ITERATION",
                IterationConfiguration = new IterationConfigurationSnapshot
                {
                    Duration = 14,
                    StartDay = 1,
                    Iterations = [Iteration("i1", "Sprint 1", "2026-07-06"), Iteration("i2", "Sprint 2", "2026-07-20")],
                    CompletedIterations = [Iteration("i0", "Sprint 0", "2026-06-22")],
                },
            },
        ],
        Views =
        [
            new ViewSnapshot
            {
                Number = 1,
                Name = "Table",
                Layout = "TABLE_LAYOUT",
                GroupByFields = [],
                SortByFields = [],
                VerticalGroupByFields = [],
                VisibleFields = ["Title", "Status"],
                Ui = new ViewUiSnapshot(),
            },
        ],
        Workflows = [new WorkflowSnapshot { Number = 1, Name = "Item closed", Enabled = true, Ui = new WorkflowUiSnapshot() }],
        Items =
        [
            DraftItem(position: 0, title: "Draft A", body: "Body A", status: "Todo"),
            DraftItem(position: 1, title: "Draft B", body: null, status: "Done"),
            new ItemSnapshot
            {
                Type = "ISSUE",
                Position = 2,
                IsArchived = false,
                Repository = "org/repo",
                Number = 1,
                FieldValues =
                [
                    new FieldValueSnapshot { FieldName = "Status", SingleSelectOptionName = "In Progress" },
                    new FieldValueSnapshot { FieldName = "Estimate", Number = 5 },
                    new FieldValueSnapshot { FieldName = "Sprint", IterationTitle = "Sprint 1" },
                ],
            },
        ],
        Collaborators = [],
        LinkedRepositories = [],
        LinkedTeams = [],
    };

    private static SingleSelectOptionSnapshot Option(string id, string name, string color, string? description = null)
        => new() { Id = id, Name = name, Color = color, Description = description };

    private static IterationSnapshot Iteration(string id, string title, string startDate, int duration = 14)
        => new() { Id = id, Title = title, StartDate = startDate, Duration = duration };

    private static BoardColumnLimitSnapshot Limit(
        string fieldName,
        int limit,
        string? option = null,
        string? iteration = null)
        => new()
        {
            FieldName = fieldName,
            SingleSelectOptionName = option,
            IterationTitle = iteration,
            Limit = limit,
        };

    private static BoardColumnSnapshot VisibleColumn(
        string fieldName,
        string? option = null,
        string? iteration = null)
        => new()
        {
            FieldName = fieldName,
            SingleSelectOptionName = option,
            IterationTitle = iteration,
        };

    private static ItemSnapshot DraftItem(int position, string title, string? body, string? status, bool archived = false) => new()
    {
        Type = "DRAFT_ISSUE",
        Position = position,
        IsArchived = archived,
        Draft = new DraftIssueSnapshot { Title = title, Body = body, Creator = "octocat", CreatedAt = "2026-07-01T00:00:00Z", Assignees = [] },
        FieldValues = status is null ? [] : [new FieldValueSnapshot { FieldName = "Status", SingleSelectOptionName = status }],
    };

    private static ProjectSnapshot WithFields(ProjectSnapshot snapshot, Func<FieldSnapshot, FieldSnapshot?> transform)
        => snapshot with { Fields = snapshot.Fields.Select(transform).Where(f => f is not null).Cast<FieldSnapshot>().ToList() };

    private static ProjectSnapshot WithItems(ProjectSnapshot snapshot, Func<ItemSnapshot, ItemSnapshot> transform)
        => snapshot with { Items = snapshot.Items.Select(transform).ToList() };

    private static ProjectSnapshot WithMultiSelectIssueField(ProjectSnapshot snapshot, IReadOnlyList<string> values)
        => snapshot with
        {
            Fields =
            [
                .. snapshot.Fields,
                new FieldSnapshot
                {
                    Name = "Teams",
                    DataType = "MULTI_SELECT",
                    Options = [Option("m1", "Platform", "PURPLE"), Option("m2", "SDK", "GREEN")],
                    IssueField = new IssueFieldConfigurationSnapshot
                    {
                        Description = "Teams involved",
                        Visibility = "ALL",
                    },
                },
            ],
            Items = snapshot.Items.Select(item => item.Type == "ISSUE"
                ? item with
                {
                    FieldValues =
                    [
                        .. item.FieldValues,
                        new FieldValueSnapshot { FieldName = "Teams", IsIssueField = true, MultiSelectOptionNames = values },
                    ],
                }
                : item).ToList(),
        };

    private static ProjectSnapshot WithOrdinaryMultiSelectField(ProjectSnapshot snapshot, IReadOnlyList<string> values)
        => snapshot with
        {
            Fields =
            [
                .. snapshot.Fields,
                new FieldSnapshot
                {
                    Name = "Areas",
                    DataType = "MULTI_SELECT",
                    Options = [Option("m1", "Platform", "PURPLE"), Option("m2", "SDK", "GREEN")],
                },
            ],
            Items = snapshot.Items.Select(item => item.Type == "ISSUE"
                ? item with
                {
                    FieldValues =
                    [
                        .. item.FieldValues,
                        new FieldValueSnapshot { FieldName = "Areas", IsIssueField = false, MultiSelectOptionNames = values },
                    ],
                }
                : item).ToList(),
        };

    private sealed class StubHandler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }
    }

    // ----- match -----

    [Fact]
    public void Identical_snapshots_produce_no_differences()
    {
        var report = ProjectVerifier.Compare(BuildSnapshot(), BuildSnapshot());

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Category_scoped_comparison_ignores_unselected_differences()
    {
        var source = BuildSnapshot();
        var target = source with
        {
            Project = source.Project with { ShortDescription = "different" },
            Views =
            [
                source.Views[0] with { Layout = "BOARD_LAYOUT" },
            ],
        };

        var report = ProjectVerifier.Compare(
            source,
            target,
            new HashSet<string>(StringComparer.Ordinal) { VerifyCategories.View });

        var category = Assert.Single(report.Categories);
        Assert.Equal(VerifyCategories.View, category.Category);
        Assert.Equal(VerifyStatus.Mismatch, category.Status);
        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifyCategories.View, difference.Category);
        Assert.DoesNotContain(report.Differences, candidate => candidate.Category == VerifyCategories.Project);
    }

    [Fact]
    public async Task VerifyAsync_reports_extra_repository_on_continuation_page()
    {
        using var handler = new StubHandler(
            """
            {"data":{"organization":{"projectV2":{
              "id":"P","title":"Fixture","public":false,"closed":false,"template":false,
              "workflows":{"nodes":[],"pageInfo":{"hasNextPage":false}},
              "repositories":{"nodes":[{"nameWithOwner":"org/expected"}],"pageInfo":{"hasNextPage":true,"endCursor":"r"}}
            }}}}
            """,
            """{"data":{"node":{"repositories":{"nodes":[{"nameWithOwner":"org/extra"}],"pageInfo":{"hasNextPage":false}}}}}""");
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, delayAsync: null);
        var verifier = new ProjectVerifier(client)
        {
            IncludedCategories = new HashSet<string>(StringComparer.Ordinal) { VerifyCategories.LinkedRepository },
        };
        var source = BuildSnapshot() with { LinkedRepositories = ["org/expected"] };
        var report = await verifier.VerifyAsync(source, "org", 42, TestContext.Current.CancellationToken);

        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifySeverity.Warning, difference.Severity);
        Assert.Contains("org/extra", difference.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyAsync_applies_post_export_hook_before_comparison()
    {
        using var handler = new StubHandler(
            """
            {"data":{"organization":{"projectV2":{"title":"Raw target","shortDescription":null,"readme":null,"public":false,"closed":false,"template":false,"views":{"pageInfo":{"hasNextPage":false},"nodes":[]},"workflows":{"pageInfo":{"hasNextPage":false},"nodes":[]},"repositories":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}
            """,
            """
            {"data":{"organization":{"projectV2":{"items":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """,
            """
            {"data":{"organization":{"projectV2":{"statusUpdates":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """,
            """
            {"data":{"organization":{"projectV2":{"fields":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """,
            """
            {"data":{"organization":{"projectV2":{"teams":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """);
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, delayAsync: null);
        var source = BuildSnapshot();
        var hookCalled = false;
        var verifier = new ProjectVerifier(client)
        {
            PostExportAsync = (target, _) =>
            {
                hookCalled = true;
                Assert.Equal("Raw target", target.Project.Title);
                return Task.FromResult(source with
                {
                    Project = source.Project with { ShortDescription = "changed by hook" },
                });
            },
        };

        var report = await verifier.VerifyAsync(
            source,
            "target-org",
            42,
            TestContext.Current.CancellationToken);

        Assert.True(hookCalled);
        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Equal("Project", difference.Category);
        Assert.Contains("short description mismatch", difference.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Project_only_verify_ignores_unrelated_mapping_preflights()
    {
        using var handler = new StubHandler(
            """
            {"data":{"organization":{"projectV2":{"title":"Fixture","shortDescription":"desc","readme":"# Readme","public":false,"closed":false,"template":false,"views":{"pageInfo":{"hasNextPage":false},"nodes":[]},"workflows":{"pageInfo":{"hasNextPage":false},"nodes":[]},"repositories":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}
            """);
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, delayAsync: null);
        var source = BuildSnapshot() with
        {
            Workflows =
            [
                new WorkflowSnapshot
                {
                    Number = 1,
                    Name = "Auto-add",
                    Enabled = true,
                    Ui = new WorkflowUiSnapshot { Repository = "repo" },
                },
            ],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "source-org", Slug = "platform", Name = "Platform" },
            ],
        };
        var verifier = new ProjectVerifier(client)
        {
            IncludedCategories = new HashSet<string>(StringComparer.Ordinal) { VerifyCategories.Project },
            RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-a/repo"] = "target/one",
                ["source-b/repo"] = "target/two",
            },
            TeamMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org/platform"] = "invalid",
            },
        };

        var report = await verifier.VerifyAsync(
            source,
            "target-org",
            42,
            TestContext.Current.CancellationToken);

        Assert.True(report.IsMatch);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Collaborator_only_verify_fetches_linked_teams()
    {
        using var handler = new StubHandler(
            """
            {"data":{"organization":{"projectV2":{"title":"Fixture","shortDescription":"desc","readme":"# Readme","public":false,"closed":false,"template":false,"views":{"pageInfo":{"hasNextPage":false},"nodes":[]},"workflows":{"pageInfo":{"hasNextPage":false},"nodes":[]},"repositories":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}
            """,
            """
            {"data":{"organization":{"projectV2":{"teams":{"nodes":[{"name":"Platform","slug":"platform","organization":{"login":"target-org"}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """);
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, delayAsync: null);
        var source = BuildSnapshot() with
        {
            Collaborators = [],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "source-org", Slug = "platform", Name = "Platform" },
            ],
        };
        var verifier = new ProjectVerifier(client)
        {
            IncludedCategories = new HashSet<string>(StringComparer.Ordinal) { VerifyCategories.Collaborator },
            TeamMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org/platform"] = "target-org/platform",
            },
            PostExportAsync = (target, _) => Task.FromResult(target with { Collaborators = [] }),
        };

        var report = await verifier.VerifyAsync(
            source,
            "target-org",
            42,
            TestContext.Current.CancellationToken);

        Assert.True(report.IsMatch);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task User_owned_verify_marks_team_links_not_applicable()
    {
        using var handler = new StubHandler(
            """
            {"data":{"user":{"projectV2":{"title":"Fixture","shortDescription":"desc","readme":"# Readme","public":false,"closed":false,"template":false,"views":{"pageInfo":{"hasNextPage":false},"nodes":[]},"workflows":{"pageInfo":{"hasNextPage":false},"nodes":[]},"repositories":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}
            """,
            """
            {"data":{"user":{"projectV2":{"items":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """,
            """
            {"data":{"user":{"projectV2":{"statusUpdates":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """,
            """
            {"data":{"user":{"projectV2":{"fields":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}}
            """);
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, delayAsync: null);
        var source = BuildSnapshot() with
        {
            Fields = [],
            Items = [],
            Views = [],
            Workflows = [],
            LinkedRepositories = [],
            Collaborators = null,
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "source", Slug = "platform", Name = "Platform" },
            ],
        };
        var verifier = new ProjectVerifier(client) { OwnerType = ProjectOwnerType.User };

        var report = await verifier.VerifyAsync(
            source,
            "target-user",
            42,
            TestContext.Current.CancellationToken);

        Assert.Contains(report.Categories, category =>
            category.Category == "TeamLink" && category.Status == VerifyStatus.NotApplicable);
        Assert.DoesNotContain(report.Differences, difference => difference.Category == "TeamLink");
    }

    [Fact]
    public void Title_difference_is_informational_only()
    {
        var source = BuildSnapshot();
        var target = source with { Project = source.Project with { Title = "Renamed on import" } };

        var report = ProjectVerifier.Compare(source, target);

        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifySeverity.Info, difference.Severity);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Project_visibility_difference_is_an_error()
    {
        var source = BuildSnapshot();
        var target = source with { Project = source.Project with { Public = true } };

        var report = ProjectVerifier.Compare(source, target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, d => d.Severity == VerifySeverity.Error && d.Category == "Project" && d.Message.Contains("visibility", StringComparison.Ordinal));
    }

    [Fact]
    public void Project_template_difference_is_an_error()
    {
        var source = BuildSnapshot() with
        {
            Project = BuildSnapshot().Project with { Template = true },
        };
        var target = source with { Project = source.Project with { Template = false } };

        var report = ProjectVerifier.Compare(source, target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, difference =>
            difference is
            {
                Severity: VerifySeverity.Error,
                Category: "Project",
            } && difference.Message.Contains("template state mismatch", StringComparison.Ordinal));
    }

    // ----- fields -----

    [Fact]
    public void Missing_field_in_target_is_an_error()
    {
        var target = WithFields(BuildSnapshot(), f => f.Name == "Estimate" ? null : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Field" && d.Message.Contains("'Estimate'", StringComparison.Ordinal) && d.Message.Contains("missing", StringComparison.Ordinal));
    }

    [Fact]
    public void Extra_field_in_target_is_a_warning()
    {
        var source = WithFields(BuildSnapshot(), f => f.Name == "Estimate" ? null : f);

        var report = ProjectVerifier.Compare(source, BuildSnapshot());

        Assert.Equal(VerifyStatus.PartialMatch, report.Status);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Warning && d.Category == "Field" && d.Message.Contains("only in the target", StringComparison.Ordinal));
    }

    [Fact]
    public void Field_data_type_mismatch_is_an_error()
    {
        var target = WithFields(BuildSnapshot(), f => f.Name == "Estimate" ? f with { DataType = "TEXT" } : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Field" && d.Message.Contains("data type mismatch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Estimate")]
    [InlineData("Status")]
    [InlineData("Notes")]
    public void Captured_field_default_difference_is_an_error(string fieldName)
    {
        var target = WithFields(BuildSnapshot(), field => field.Name == fieldName
            ? field with
            {
                DefaultValue = field.DataType switch
                {
                    "NUMBER" => new FieldDefaultValueSnapshot { Number = 0 },
                    "SINGLE_SELECT" => new FieldDefaultValueSnapshot { SingleSelectOptionName = "Done" },
                    _ => new FieldDefaultValueSnapshot { Text = "different" },
                },
            }
            : field);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == VerifyCategories.Field
            && difference.Message.Contains($"field '{fieldName}': default value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Single_select_default_is_compared_by_name_not_option_id()
    {
        var target = WithFields(BuildSnapshot(), field => field.Name == "Status"
            ? field with
            {
                Options = field.Options!.Select(option => option with { Id = "target-" + option.Id }).ToList(),
            }
            : field);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == VerifyCategories.Field
            && difference.Message.Contains("default value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Captured_cleared_default_matches_captured_cleared_target()
    {
        var source = WithFields(BuildSnapshot(), field => field.Name == "Estimate"
            ? field with { DefaultValue = new FieldDefaultValueSnapshot() }
            : field);
        var target = WithFields(BuildSnapshot(), field => field.Name == "Estimate"
            ? field with { DefaultValue = new FieldDefaultValueSnapshot() }
            : field);

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == VerifyCategories.Field
            && difference.Message.Contains("default value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Captured_source_default_with_uncaptured_target_is_not_verified()
    {
        var target = WithFields(BuildSnapshot(), field => field with { DefaultValue = null });

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Equal(
            VerifyStatus.NotVerified,
            report.Categories.Single(category => category.Category == VerifyCategories.Field).Status);
    }

    [Fact]
    public void Option_color_difference_is_an_error()
    {
        var target = WithFields(BuildSnapshot(), f => f.Name == "Status"
            ? f with { Options = [Option("1", "Todo", "RED"), Option("2", "In Progress", "YELLOW"), Option("3", "Done", "GREEN")] }
            : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Field" && d.Message.Contains("color mismatch", StringComparison.Ordinal) && d.Message.Contains("'Todo'", StringComparison.Ordinal));
    }

    [Fact]
    public void Option_order_difference_is_an_error()
    {
        var target = WithFields(BuildSnapshot(), f => f.Name == "Status"
            ? f with { Options = [Option("2", "In Progress", "YELLOW"), Option("1", "Todo", "GRAY"), Option("3", "Done", "GREEN")] }
            : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Field" && d.Message.Contains("name mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Issue_field_visibility_difference_is_an_error()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["Platform"]);
        var target = WithFields(source, field => field.Name == "Teams"
            ? field with
            {
                IssueField = field.IssueField! with { Visibility = "ORG_ONLY" },
            }
            : field);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "Field"
            && difference.Message.Contains("Issue Field visibility mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Same_named_project_and_issue_fields_are_matched_by_identity()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["Platform"]);
        var teamsIssueField = source.Fields.Single(field => field.Name == "Teams");
        var target = source with
        {
            Fields =
            [
                .. source.Fields.Where(field => field.Name != "Teams"),
                new FieldSnapshot { Name = "Teams", DataType = "TEXT" },
                teamsIssueField,
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == "Field" && difference.Severity == VerifySeverity.Error);
        Assert.Contains(report.Differences, difference =>
            difference.Category == "Field"
            && difference.Severity == VerifySeverity.Warning
            && difference.Message == "field 'Teams' (TEXT) exists only in the target");
    }

    [Fact]
    public void Iterations_are_matched_by_title_ignoring_completed_classification()
    {
        // The target reports "Sprint 1" as completed (time passed since import); still a match.
        var target = WithFields(BuildSnapshot(), f => f.Name == "Sprint"
            ? f with
            {
                IterationConfiguration = f.IterationConfiguration! with
                {
                    Iterations = [Iteration("x2", "Sprint 2", "2026-07-20")],
                    CompletedIterations = [Iteration("x1", "Sprint 1", "2026-07-06"), Iteration("x0", "Sprint 0", "2026-06-22")],
                },
            }
            : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Empty(report.Differences);
    }

    [Fact]
    public void Iteration_start_date_difference_is_an_error()
    {
        var target = WithFields(BuildSnapshot(), f => f.Name == "Sprint"
            ? f with
            {
                IterationConfiguration = f.IterationConfiguration! with
                {
                    Iterations = [Iteration("i1", "Sprint 1", "2026-07-07"), Iteration("i2", "Sprint 2", "2026-07-20")],
                },
            }
            : f);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Field" && d.Message.Contains("start date mismatch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(7, 1, true, "iteration default duration mismatch")]
    [InlineData(14, 7, true, "iteration start day mismatch")]
    [InlineData(7, 1, false, "iteration default duration mismatch")]
    [InlineData(14, 7, false, "iteration start day mismatch")]
    public void Iteration_default_drift_is_detected_and_repair_restores_match(
        int duration, int startDay, bool empty, string expectedMessage)
    {
        var source = BuildSnapshot() with { Items = [] };
        if (empty)
        {
            source = WithFields(source, field => field.Name == "Sprint"
                ? field with
                {
                    IterationConfiguration = field.IterationConfiguration! with { Iterations = [], CompletedIterations = [] },
                }
                : field);
        }

        var target = WithFields(source, field => field.Name == "Sprint"
            ? field with
            {
                IterationConfiguration = field.IterationConfiguration! with { Duration = duration, StartDay = startDay },
            }
            : field);
        var report = ProjectVerifier.Compare(source, target);
        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Equal(VerifyCategories.Field, difference.Category);
        Assert.Contains(expectedMessage, difference.Message, StringComparison.Ordinal);
        Assert.Equal(VerifyStatus.Mismatch, Assert.Single(report.Categories, category => category.Category == VerifyCategories.Field).Status);

        var repaired = WithFields(target, field => field.Name == "Sprint"
            ? field with
            {
                IterationConfiguration = field.IterationConfiguration! with { Duration = 14, StartDay = 1 },
            }
            : field);
        Assert.True(ProjectVerifier.Compare(source, repaired).IsMatch);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Missing_and_uninitialized_iteration_configurations_are_equivalent(bool sourceCaptured, bool targetCaptured)
    {
        var uninitialized = new IterationConfigurationSnapshot { Duration = 0, StartDay = 0, Iterations = [], CompletedIterations = [] };
        var source = WithFields(BuildSnapshot() with { Items = [] }, field => field.Name == "Sprint"
            ? field with { IterationConfiguration = sourceCaptured ? uninitialized : null }
            : field);
        var target = WithFields(source, field => field.Name == "Sprint"
            ? field with { IterationConfiguration = targetCaptured ? uninitialized : null }
            : field);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
        Assert.Equal(VerifyStatus.Match, Assert.Single(report.Categories, category => category.Category == VerifyCategories.Field).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Uninitialized_and_initialized_empty_schedules_do_not_match(bool captured, bool reverse)
    {
        var uninitialized = new IterationConfigurationSnapshot { Duration = 0, StartDay = 0, Iterations = [], CompletedIterations = [] };
        var unset = WithFields(BuildSnapshot() with { Items = [] }, field => field.Name == "Sprint"
            ? field with { IterationConfiguration = captured ? uninitialized : null }
            : field);
        var initialized = WithFields(unset, field => field.Name == "Sprint"
            ? field with { IterationConfiguration = uninitialized with { Duration = 14, StartDay = 1 } }
            : field);

        var report = reverse ? ProjectVerifier.Compare(initialized, unset) : ProjectVerifier.Compare(unset, initialized);

        Assert.Equal(2, report.ErrorCount);
        Assert.Contains(report.Differences, difference => difference.Message.Contains("iteration default duration mismatch", StringComparison.Ordinal));
        Assert.Contains(report.Differences, difference => difference.Message.Contains("iteration start day mismatch", StringComparison.Ordinal));
        Assert.Equal(VerifyStatus.Mismatch, Assert.Single(report.Categories, category => category.Category == VerifyCategories.Field).Status);
    }

    [Fact]
    public void Missing_configuration_does_not_hide_iteration_entries_in_the_target()
    {
        var source = WithFields(BuildSnapshot() with { Items = [] }, field => field.Name == "Sprint"
            ? field with { IterationConfiguration = null }
            : field);
        var target = WithFields(source, field => field.Name == "Sprint"
            ? field with
            {
                IterationConfiguration = new IterationConfigurationSnapshot
                {
                    Duration = 0, StartDay = 0,
                    Iterations = [Iteration("synthetic", "Unexpected", "2026-07-06")],
                    CompletedIterations = [],
                },
            }
            : field);

        var report = ProjectVerifier.Compare(source, target);

        var difference = Assert.Single(report.Differences);
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Contains("exists only in the target", difference.Message, StringComparison.Ordinal);
    }

    // ----- views / workflows -----

    [Fact]
    public void View_and_workflow_differences_are_errors_since_the_browser_module_migrates_them()
    {
        var source = BuildSnapshot();
        var target = source with
        {
            Views = [source.Views[0] with { Name = "View 1" }],
            Workflows = [source.Workflows[0] with { Enabled = false }],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, d => d.Severity == VerifySeverity.Error && d.Category == "View" && d.Message.Contains("'Table'", StringComparison.Ordinal) && d.Message.Contains("missing", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d => d.Severity == VerifySeverity.Error && d.Category == "View" && d.Message.Contains("'View 1'", StringComparison.Ordinal) && d.Message.Contains("only in the target", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d => d.Severity == VerifySeverity.Error && d.Category == "Workflow" && d.Message.Contains("enabled state mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void View_layout_mismatch_is_an_error()
    {
        var source = BuildSnapshot();
        var target = source with { Views = [source.Views[0] with { Layout = "BOARD_LAYOUT" }] };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "View" && d.Message.Contains("layout mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Graphql_view_settings_are_compared_without_browser_automation()
    {
        var source = BuildSnapshot();
        var target = source with
        {
            Views =
            [
                source.Views[0] with
                {
                    Filter = "is:open",
                    VisibleFields = ["Status", "Title"],
                    GroupByFields = ["Status"],
                    VerticalGroupByFields = ["Assignees"],
                    SortByFields = [new SortByFieldSnapshot { Field = "Status", Direction = "DESC" }],
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(5, report.Differences.Count(difference =>
            difference.Severity == VerifySeverity.Error && difference.Category == "View"));
        Assert.Equal(VerifyStatus.Mismatch, report.Status);
    }

    [Fact]
    public void Captured_view_tab_order_is_compared_when_both_snapshots_include_positions()
    {
        var baseline = BuildSnapshot();
        var table = baseline.Views[0] with { Number = 7, TabPosition = 0 };
        var board = table with { Number = 3, TabPosition = 1, Name = "Board", Layout = "BOARD_LAYOUT" };
        var source = baseline with { Views = [table, board] };
        var target = baseline with
        {
            Views =
            [
                table with { TabPosition = 1 },
                board with { TabPosition = 0 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "View"
            && difference.Message.Contains("tab order mismatch", StringComparison.Ordinal)
            && difference.Message.Contains("Table, Board", StringComparison.Ordinal)
            && difference.Message.Contains("Board, Table", StringComparison.Ordinal));
    }

    [Fact]
    public void Legacy_view_positions_do_not_require_order_verification()
    {
        var baseline = BuildSnapshot();
        var table = baseline.Views[0] with { Number = 7, TabPosition = null };
        var board = table with { Number = 3, Name = "Board", Layout = "BOARD_LAYOUT" };
        var source = baseline with { Views = [table, board] };
        var target = baseline with { Views = [board, table] };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == "View"
            && difference.Message.Contains("tab order", StringComparison.Ordinal));
    }

    [Fact]
    public void Positioned_duplicate_view_names_use_api_settings_to_detect_a_swap()
    {
        var baseline = BuildSnapshot();
        var todo = baseline.Views[0] with
        {
            Number = 7,
            TabPosition = 0,
            Name = "Duplicate",
            Filter = "status:Todo",
        };
        var done = todo with
        {
            Number = 9,
            TabPosition = 1,
            Filter = "status:Done",
        };
        var source = baseline with { Views = [todo, done] };
        var target = baseline with
        {
            Views =
            [
                done with { Number = 21, TabPosition = 0 },
                todo with { Number = 22, TabPosition = 1 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "View"
            && difference.Message.Contains("views named 'Duplicate'", StringComparison.Ordinal)
            && difference.Message.Contains("tab order mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Positioned_duplicate_view_names_use_ui_settings_to_detect_a_swap()
    {
        var baseline = BuildSnapshot();
        var status = baseline.Views[0] with
        {
            Number = 7,
            TabPosition = 0,
            Name = "Duplicate",
            Ui = new ViewUiSnapshot { SliceBy = "Status" },
        };
        var assignees = status with
        {
            Number = 9,
            TabPosition = 1,
            Ui = new ViewUiSnapshot { SliceBy = "Assignees" },
        };
        var source = baseline with { Views = [status, assignees] };
        var target = baseline with
        {
            Views =
            [
                assignees with { Number = 21, TabPosition = 0 },
                status with { Number = 22, TabPosition = 1 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "View"
            && difference.Message.Contains("views named 'Duplicate'", StringComparison.Ordinal)
            && difference.Message.Contains("tab order mismatch", StringComparison.Ordinal)
            && difference.Message.Contains("combined API and UI settings", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_view_names_do_not_pair_uncaptured_visibility_with_different_ui_settings()
    {
        var baseline = BuildSnapshot();
        var first = baseline.Views[0] with
        {
            Number = 7,
            Name = "Duplicate",
            Ui = new ViewUiSnapshot
            {
                FieldSum = ["Count"],
                VisibleColumns = [VisibleColumn("Status", option: "Todo")],
            },
        };
        var second = first with
        {
            Number = 9,
            Ui = new ViewUiSnapshot
            {
                FieldSum = ["Fixture Number"],
                VisibleColumns = [VisibleColumn("Status", option: "Todo")],
            },
        };
        var source = baseline with { Views = [first, second] };
        var target = baseline with
        {
            Views =
            [
                first with { Number = 21 },
                second with
                {
                    Number = 22,
                    Ui = new ViewUiSnapshot
                    {
                        FieldSum = ["Different"],
                        VisibleColumns = null,
                    },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column visibility was captured", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_view_names_report_visibility_uncaptured_when_limits_are_also_uncaptured()
    {
        var baseline = BuildSnapshot();
        var captured = baseline.Views[0] with
        {
            Number = 7,
            Name = "Duplicate",
            Layout = "BOARD_LAYOUT",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                VisibleColumns = [VisibleColumn("Status", option: "Todo")],
            },
        };
        var legacy = captured with
        {
            Number = 9,
            Ui = new ViewUiSnapshot(),
        };
        var source = baseline with { Views = [captured, legacy] };
        var target = baseline with
        {
            Views =
            [
                captured with { Number = 21, Ui = new ViewUiSnapshot() },
                legacy with
                {
                    Number = 22,
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                        VisibleColumns = [VisibleColumn("Status", option: "Done")],
                    },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column visibility was captured", StringComparison.Ordinal));
    }

    [Fact]
    public void Uncaptured_target_visibility_does_not_create_a_spurious_filter_mismatch()
    {
        var baseline = BuildSnapshot();
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            Filter = "-status:Done",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot
            {
                VisibleColumns = [VisibleColumn("Status", option: "Todo")],
            },
        };
        var targetBoard = sourceBoard with
        {
            Number = 9,
            Ui = new ViewUiSnapshot(),
        };

        var report = ProjectVerifier.Compare(
            baseline with { Views = [sourceBoard] },
            baseline with { Views = [targetBoard] });

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column visibility was captured", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Message.Contains("filter mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Uncaptured_Board_visibility_preserves_negative_qualifiers_as_filter_state()
    {
        var baseline = BuildSnapshot();
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            Filter = "-status:Done",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot(),
        };
        var targetBoard = sourceBoard with
        {
            Number = 9,
            Filter = "-status:Todo",
        };

        var difference = Assert.Single(
            ProjectVerifier.Compare(
                baseline with { Views = [sourceBoard] },
                baseline with { Views = [targetBoard] }).Differences,
            candidate => candidate.Category == "View"
                && candidate.Message.Contains("filter mismatch", StringComparison.Ordinal));

        Assert.Equal(VerifySeverity.Error, difference.Severity);
    }

    [Fact]
    public void Duplicate_view_names_match_uncaptured_limits_by_visibility()
    {
        var baseline = BuildSnapshot();
        var todo = baseline.Views[0] with
        {
            Number = 7,
            Name = "Duplicate",
            Layout = "BOARD_LAYOUT",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                VisibleColumns = [VisibleColumn("Status", option: "Todo")],
            },
        };
        var done = todo with
        {
            Number = 9,
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                VisibleColumns = [VisibleColumn("Status", option: "Done")],
            },
        };
        var source = baseline with { Views = [todo, done] };
        var target = baseline with
        {
            Views =
            [
                todo with
                {
                    Number = 21,
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits = null,
                        VisibleColumns = [VisibleColumn("Status", option: "Todo")],
                    },
                },
                done with { Number = 22 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column limits were captured", StringComparison.Ordinal));
    }

    [Fact]
    public void View_ui_is_not_verified_when_target_ui_was_not_read()
    {
        var source = BuildSnapshot();
        var target = source with { Views = [source.Views[0] with { Ui = null }] };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.NotVerified, report.Status);
        Assert.Contains(report.Categories, category =>
            category.Category == "View" && category.Status == VerifyStatus.NotVerified);
        Assert.False(report.IsMatch);
    }

    [Fact]
    public void Board_column_limits_compare_by_logical_identity_and_report_each_drift()
    {
        var baseline = BuildSnapshot();
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            Filter = "-status:Done is:open",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits =
                [
                    Limit("Status", option: "Todo", limit: 1),
                    Limit("Status", option: "In Progress", limit: 2),
                ],
            },
        };
        var source = baseline with { Views = [sourceBoard] };
        var target = baseline with
        {
            Views =
            [
                sourceBoard with
                {
                    Number = 9,
                    Filter = "-status:\"In Progress\" is:open",
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits =
                        [
                            Limit("Status", option: "Todo", limit: 3),
                            Limit("Status", option: "Done", limit: 4),
                        ],
                    },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);
        var differences = report.Differences
            .Where(difference => difference.Category == "View"
                && difference.Message.Contains("Board limit mismatch", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(differences, difference =>
            difference.Message.Contains("'Todo' (source 1, target 3)", StringComparison.Ordinal));
        Assert.Contains(differences, difference =>
            difference.Message.Contains("'In Progress' (source 2, target unlimited)", StringComparison.Ordinal));
        Assert.Contains(differences, difference =>
            difference.Message.Contains("'Done' (source unlimited, target 4)", StringComparison.Ordinal));
        Assert.Equal(3, differences.Count);
    }

    [Fact]
    public void Legacy_uncaptured_Board_limits_do_not_compare_target_state()
    {
        var source = BuildSnapshot();
        var target = source with
        {
            Views =
            [
                source.Views[0] with
                {
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                    },
                },
            ],
        };

        Assert.DoesNotContain(ProjectVerifier.Compare(source, target).Differences, difference =>
            difference.Category == "View");
    }

    [Fact]
    public void Board_column_visibility_reports_each_logical_value_drift()
    {
        var baseline = BuildSnapshot();
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot
            {
                VisibleColumns =
                [
                    VisibleColumn("Status", option: "Todo"),
                    VisibleColumn("Status", option: "In Progress"),
                ],
            },
        };
        var source = baseline with { Views = [sourceBoard] };
        var target = baseline with
        {
            Views =
            [
                sourceBoard with
                {
                    Number = 9,
                    Ui = new ViewUiSnapshot
                    {
                        VisibleColumns =
                        [
                            VisibleColumn("Status", option: "Todo"),
                            VisibleColumn("Status", option: "Done"),
                        ],
                    },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);
        var differences = report.Differences
            .Where(difference => difference.Category == "View"
                && difference.Message.Contains("Board column visibility mismatch", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(differences, difference =>
            difference.Message.Contains("'In Progress' (source visible, target hidden)", StringComparison.Ordinal));
        Assert.Contains(differences, difference =>
            difference.Message.Contains("'Done' (source hidden, target visible)", StringComparison.Ordinal));
        Assert.Equal(2, differences.Count);
        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == "View"
            && difference.Message.Contains("filter mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Board_column_visibility_rejects_duplicate_logical_values()
    {
        var baseline = BuildSnapshot();
        var visible = VisibleColumn("Status", option: "Todo");
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot { VisibleColumns = [visible, visible] },
        };
        var source = baseline with { Views = [sourceBoard] };
        var target = baseline with
        {
            Views =
            [
                sourceBoard with
                {
                    Ui = new ViewUiSnapshot { VisibleColumns = [visible] },
                },
            ],
        };

        var difference = Assert.Single(ProjectVerifier.Compare(source, target).Differences, candidate =>
            candidate.Category == "View"
            && candidate.Message.Contains("duplicate logical columns", StringComparison.Ordinal));

        Assert.Equal(VerifySeverity.Error, difference.Severity);
    }

    [Fact]
    public void Legacy_uncaptured_Board_visibility_does_not_compare_target_state()
    {
        var source = BuildSnapshot();
        var target = source with
        {
            Views =
            [
                source.Views[0] with
                {
                    Ui = new ViewUiSnapshot
                    {
                        VisibleColumns = [VisibleColumn("Status", option: "Todo")],
                    },
                },
            ],
        };

        Assert.DoesNotContain(ProjectVerifier.Compare(source, target).Differences, difference =>
            difference.Category == "View");
    }

    [Fact]
    public void Target_only_Board_visibility_does_not_hide_source_filter_drift()
    {
        var baseline = BuildSnapshot();
        var sourceBoard = baseline.Views[0] with
        {
            Name = "Board",
            Layout = "BOARD_LAYOUT",
            Filter = "-status:Done",
            VerticalGroupByFields = ["Status"],
            Ui = new ViewUiSnapshot(),
        };
        var targetBoard = sourceBoard with
        {
            Number = 9,
            Filter = "-status:Todo",
            Ui = new ViewUiSnapshot
            {
                VisibleColumns = [VisibleColumn("Status", option: "Done")],
            },
        };

        var difference = Assert.Single(
            ProjectVerifier.Compare(
                baseline with { Views = [sourceBoard] },
                baseline with { Views = [targetBoard] }).Differences,
            candidate => candidate.Category == "View"
                && candidate.Message.Contains("filter mismatch", StringComparison.Ordinal));

        Assert.Equal(VerifySeverity.Error, difference.Severity);
    }

    [Fact]
    public void Captured_Board_visibility_is_not_verified_when_target_capture_is_unavailable()
    {
        var baseline = BuildSnapshot();
        var source = baseline with
        {
            Views =
            [
                baseline.Views[0] with
                {
                    Ui = new ViewUiSnapshot
                    {
                        VisibleColumns = [VisibleColumn("Status", option: "Todo")],
                    },
                },
            ],
        };
        var target = source with
        {
            Views = [source.Views[0] with { Ui = new ViewUiSnapshot() }],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.NotVerified, report.Status);
        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column visibility", StringComparison.Ordinal));
    }

    [Fact]
    public void Captured_Board_limits_are_not_verified_when_target_capture_is_unavailable()
    {
        var baseline = BuildSnapshot();
        var source = baseline with
        {
            Views =
            [
                baseline.Views[0] with
                {
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
                    },
                },
            ],
        };
        var target = source with
        {
            Views = [source.Views[0] with { Ui = new ViewUiSnapshot() }],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.NotVerified, report.Status);
        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column limits", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_views_with_matching_captured_and_legacy_limit_states_are_verified()
    {
        var baseline = BuildSnapshot();
        var captured = baseline.Views[0] with
        {
            Number = 1,
            Name = "Duplicate",
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
            },
        };
        var legacy = captured with
        {
            Number = 2,
            Filter = "status:Done",
            Ui = new ViewUiSnapshot(),
        };
        var source = baseline with { Views = [captured, legacy] };
        var target = baseline with
        {
            Views =
            [
                legacy with { Number = 8 },
                captured with { Number = 9 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == "View");
    }

    [Fact]
    public void Duplicate_views_report_uncaptured_limits_when_other_captured_limits_differ()
    {
        var baseline = BuildSnapshot();
        var captured = baseline.Views[0] with
        {
            Name = "Duplicate",
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
            },
        };
        var legacy = captured with { Ui = new ViewUiSnapshot() };
        var source = baseline with { Views = [captured, legacy] };
        var target = baseline with
        {
            Views =
            [
                captured with
                {
                    Number = 8,
                    Ui = new ViewUiSnapshot
                    {
                        BoardColumnLimits = [Limit("Status", option: "Todo", limit: 2)],
                    },
                },
                legacy with { Number = 9 },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.NotVerified, report.Status);
        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("Board column limits", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_views_match_captured_limits_before_legacy_wildcards()
    {
        var baseline = BuildSnapshot();
        var capturedA = baseline.Views[0] with
        {
            Name = "Duplicate",
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 1)],
            },
        };
        var capturedB = capturedA with
        {
            Ui = new ViewUiSnapshot
            {
                BoardColumnLimits = [Limit("Status", option: "Todo", limit: 2)],
            },
        };
        var legacy = capturedA with { Ui = new ViewUiSnapshot() };
        var source = baseline with { Views = [legacy, capturedA] };
        var target = baseline with
        {
            Views = [capturedA with { Number = 8 }, capturedB with { Number = 9 }],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category == "View");
    }

    [Fact]
    public void Duplicate_view_names_are_compared_as_setting_multisets()
    {
        var baseline = BuildSnapshot();
        var first = baseline.Views[0] with
        {
            Number = 1,
            Filter = "status:Todo",
            Ui = new ViewUiSnapshot { SliceBy = "Status" },
        };
        var second = baseline.Views[0] with
        {
            Number = 2,
            Filter = "status:Done",
            Ui = new ViewUiSnapshot { SliceBy = "Assignees" },
        };
        var source = baseline with { Views = [first, second] };
        var reordered = baseline with { Views = [second with { Number = 8 }, first with { Number = 9 }] };

        Assert.DoesNotContain(ProjectVerifier.Compare(source, reordered).Differences, difference =>
            difference.Category == "View");

        var drifted = baseline with
        {
            Views = [second with { Number = 8 }, first with { Number = 9, Filter = "status:In Progress" }],
        };
        var report = ProjectVerifier.Compare(source, drifted);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "View"
            && difference.Message.Contains("API-visible settings", StringComparison.Ordinal));

        var swappedUi = baseline with
        {
            Views =
            [
                first with { Number = 8, Ui = second.Ui },
                second with { Number = 9, Ui = first.Ui },
            ],
        };
        var swappedReport = ProjectVerifier.Compare(source, swappedUi);
        Assert.Contains(swappedReport.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "View"
            && difference.Message.Contains("combined API and UI settings", StringComparison.Ordinal));
    }

    [Fact]
    public void Workflow_ui_differences_are_errors_when_both_sides_carry_ui()
    {
        var ui = new WorkflowUiSnapshot
        {
            ContentTypes = ["ISSUE", "PULL_REQUEST"],
            StatusValue = "Done",
            Filter = "is:issue is:open",
            Repository = "fixture-repo",
        };
        var source = BuildSnapshot();
        source = source with { Workflows = [source.Workflows[0] with { Ui = ui }] };
        var target = source with
        {
            Workflows =
            [
                source.Workflows[0] with
                {
                    Ui = ui with { StatusValue = "Todo", Repository = "other-repo" },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.Mismatch, report.Status);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Workflow" && d.Message.Contains("status value mismatch", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Workflow" && d.Message.Contains("repository mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Workflow_ui_is_not_verified_when_one_side_has_no_ui()
    {
        var source = BuildSnapshot();
        source = source with
        {
            Workflows = [source.Workflows[0] with { Ui = new WorkflowUiSnapshot { StatusValue = "Done" } }],
        };

        var target = BuildSnapshot() with
        {
            Workflows = [BuildSnapshot().Workflows[0] with { Ui = null }],
        };
        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.NotVerified, report.Status);
        Assert.Contains(report.Categories, category =>
            category.Category == "Workflow" && category.Status == VerifyStatus.NotVerified);
    }

    [Fact]
    public void Unordered_ui_selections_and_repository_casing_do_not_cause_drift()
    {
        var baseline = BuildSnapshot();
        var source = baseline with
        {
            Views =
            [
                baseline.Views[0] with
                {
                    Ui = new ViewUiSnapshot
                    {
                        FieldSum = ["Count", "Estimate"],
                        Roadmap = new RoadmapSettingsSnapshot { Markers = ["Milestone", "Date"] },
                    },
                },
            ],
            Workflows =
            [
                baseline.Workflows[0] with
                {
                    Ui = new WorkflowUiSnapshot
                    {
                        ContentTypes = ["ISSUE", "PULL_REQUEST"],
                        Repository = "TargetOrg/Repo",
                    },
                },
            ],
        };
        var target = source with
        {
            Views =
            [
                source.Views[0] with
                {
                    Ui = source.Views[0].Ui! with
                    {
                        FieldSum = ["Estimate", "Count"],
                        Roadmap = source.Views[0].Ui!.Roadmap! with { Markers = ["Date", "Milestone"] },
                    },
                },
            ],
            Workflows =
            [
                source.Workflows[0] with
                {
                    Ui = source.Workflows[0].Ui! with
                    {
                        ContentTypes = ["PULL_REQUEST", "ISSUE"],
                        Repository = "targetorg/repo",
                    },
                },
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference =>
            difference.Category is "View" or "Workflow");
    }

    [Fact]
    public void Duplicate_workflow_names_are_compared_as_setting_multisets()
    {
        var baseline = BuildSnapshot();
        var first = baseline.Workflows[0] with
        {
            Number = 1,
            Ui = new WorkflowUiSnapshot { Filter = "is:issue", StatusValue = "Todo" },
        };
        var second = baseline.Workflows[0] with
        {
            Number = 2,
            Ui = new WorkflowUiSnapshot { Filter = "is:pr", StatusValue = "Done" },
        };
        var source = baseline with { Workflows = [first, second] };
        var reordered = baseline with { Workflows = [second with { Number = 8 }, first with { Number = 9 }] };

        Assert.DoesNotContain(ProjectVerifier.Compare(source, reordered).Differences, difference =>
            difference.Category == "Workflow");

        var drifted = baseline with
        {
            Workflows =
            [
                second with { Number = 8 },
                first with { Number = 9, Ui = first.Ui! with { Filter = "is:open" } },
            ],
        };
        var report = ProjectVerifier.Compare(source, drifted);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "Workflow"
            && difference.Message.Contains("UI settings", StringComparison.Ordinal));
    }

    // ----- items -----

    [Fact]
    public void Item_count_mismatch_is_an_error()
    {
        var source = BuildSnapshot();
        var target = source with { Items = source.Items.Take(2).ToList() };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Item" && d.Message.Contains("item count mismatch", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Item" && d.Message.Contains("missing in the target", StringComparison.Ordinal));
    }

    [Fact]
    public void Item_field_value_difference_is_an_error()
    {
        var target = WithItems(BuildSnapshot(), i => i.Draft?.Title == "Draft A"
            ? i with { FieldValues = [new FieldValueSnapshot { FieldName = "Status", SingleSelectOptionName = "Done" }] }
            : i);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.False(report.IsMatch);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error
            && d.Category == "Item"
            && d.Message.Contains("draft 'Draft A'", StringComparison.Ordinal)
            && d.Message.Contains("'Status' value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_select_values_are_order_independent()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["Platform", "SDK"]);
        var target = WithMultiSelectIssueField(BuildSnapshot(), ["SDK", "Platform"]);

        var report = ProjectVerifier.Compare(source, target);

        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Ordinary_multi_select_values_are_order_independent()
    {
        var source = WithOrdinaryMultiSelectField(BuildSnapshot(), ["Platform", "SDK"]);
        var target = WithOrdinaryMultiSelectField(BuildSnapshot(), ["SDK", "Platform"]);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Legacy_issue_field_value_without_discriminator_uses_field_definition()
    {
        var target = WithMultiSelectIssueField(BuildSnapshot(), ["Platform"]);
        var source = target with
        {
            Items = target.Items.Select(item => item.Type == "ISSUE"
                ? item with
                {
                    FieldValues = item.FieldValues.Select(value =>
                        value is { FieldName: "Teams", IsIssueField: true }
                            ? value with { IsIssueField = null }
                            : value).ToList(),
                }
                : item).ToList(),
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Same_named_project_and_issue_field_values_are_compared_independently()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["Platform"]);
        source = source with
        {
            Fields = [.. source.Fields, new FieldSnapshot { Name = "Teams", DataType = "TEXT" }],
            Items = source.Items.Select(item => item.Type == "ISSUE"
                ? item with
                {
                    FieldValues =
                    [
                        .. item.FieldValues,
                        new FieldValueSnapshot { FieldName = "Teams", IsIssueField = false, Text = "source notes" },
                    ],
                }
                : item).ToList(),
        };
        var target = source with
        {
            Items = source.Items.Select(item => item.Type == "ISSUE"
                ? item with
                {
                    FieldValues = item.FieldValues.Select(value =>
                        value is { FieldName: "Teams", IsIssueField: false }
                            ? value with { Text = "target notes" }
                            : value).ToList(),
                }
                : item).ToList(),
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Category == "Item"
            && difference.Message.Contains("field 'Teams' value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_select_value_difference_is_an_error()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["Platform", "SDK"]);
        var target = WithMultiSelectIssueField(BuildSnapshot(), ["Platform"]);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "Item"
            && difference.Message.Contains("field 'Teams' value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_select_values_with_delimiters_are_compared_structurally()
    {
        var source = WithMultiSelectIssueField(BuildSnapshot(), ["A, B", "C"]);
        var target = WithMultiSelectIssueField(BuildSnapshot(), ["A", "B, C"]);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "Item"
            && difference.Message.Contains("field 'Teams' value mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Ordinary_multi_select_values_with_delimiters_are_compared_structurally()
    {
        var source = WithOrdinaryMultiSelectField(BuildSnapshot(), ["A, B", "C"]);
        var target = WithOrdinaryMultiSelectField(BuildSnapshot(), ["A", "B, C"]);

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, difference =>
            difference.Severity == VerifySeverity.Error
            && difference.Category == "Item"
            && difference.Message.Contains("field 'Areas' value mismatch", StringComparison.Ordinal));
        Assert.False(report.IsMatch);
    }

    [Fact]
    public void Item_order_difference_is_an_error()
    {
        var source = BuildSnapshot();
        var target = WithItems(source, i => i.Position switch
        {
            0 => i with { Position = 1 },
            1 => i with { Position = 0 },
            _ => i,
        });

        var report = ProjectVerifier.Compare(source, target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Item" && d.Message.Contains("order mismatch at position 0", StringComparison.Ordinal));
    }

    [Fact]
    public void Archived_item_position_differences_are_ignored()
    {
        // Archived items cannot be repositioned via the API, so only the relative order
        // of non-archived items is compared.
        var source = BuildSnapshot() with
        {
            Items =
            [
                DraftItem(position: 0, title: "Archived", body: null, status: null, archived: true),
                DraftItem(position: 1, title: "Draft A", body: null, status: null),
                DraftItem(position: 2, title: "Draft B", body: null, status: null),
            ],
        };
        var target = source with
        {
            Items =
            [
                DraftItem(position: 0, title: "Draft A", body: null, status: null),
                DraftItem(position: 1, title: "Draft B", body: null, status: null),
                DraftItem(position: 2, title: "Archived", body: null, status: null, archived: true),
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, d => d.Message.Contains("order mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void Archived_state_difference_is_an_error()
    {
        var target = WithItems(BuildSnapshot(), i => i.Draft?.Title == "Draft B" ? i with { IsArchived = true } : i);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Item" && d.Message.Contains("archived state mismatch", StringComparison.Ordinal));
    }

    // ----- draft attribution note -----

    [Fact]
    public void Draft_body_with_imported_attribution_note_matches_the_original()
    {
        // The target carries exactly what ItemImporter writes on import.
        var target = WithItems(BuildSnapshot(), i => i.Draft is null
            ? i
            : i with { Draft = i.Draft with { Body = ItemImporter.BuildDraftBody(i.Draft) } });

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Empty(report.Differences);
    }

    [Fact]
    public void Draft_body_difference_beyond_the_note_is_an_error()
    {
        var target = WithItems(BuildSnapshot(), i => i.Draft?.Title == "Draft A"
            ? i with { Draft = i.Draft with { Body = ItemImporter.BuildDraftBody(i.Draft with { Body = "Tampered body" }) } }
            : i);

        var report = ProjectVerifier.Compare(BuildSnapshot(), target);

        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Category == "Item" && d.Message.Contains("draft body mismatch", StringComparison.Ordinal));
    }

    // ----- collaborators / linked repositories -----

    [Fact]
    public void Collaborators_are_not_verified_when_either_side_is_null()
    {
        // Exports always leave collaborators null (no read API), so a null side must not
        // produce differences even when the other side carries collaborators.
        var withCollaborators = BuildSnapshot() with
        {
            Collaborators = [new CollaboratorSnapshot { Type = "USER", Login = "octocat", Role = "WRITER" }],
        };

        var withoutCollaborators = BuildSnapshot() with { Collaborators = null };
        Assert.Equal(VerifyStatus.NotVerified, ProjectVerifier.Compare(withCollaborators, withoutCollaborators).Status);
        Assert.Equal(VerifyStatus.NotVerified, ProjectVerifier.Compare(withoutCollaborators, withCollaborators).Status);
    }

    [Fact]
    public void Missing_collaborators_and_role_differences_are_errors()
    {
        var source = BuildSnapshot() with
        {
            Collaborators =
            [
                new CollaboratorSnapshot { Type = "USER", Login = "octocat", Role = "WRITER" },
                new CollaboratorSnapshot { Type = "TEAM", Login = "fixture-team", Role = "READER" },
            ],
        };
        var target = BuildSnapshot() with
        {
            Collaborators =
            [
                new CollaboratorSnapshot { Type = "USER", Login = "Octocat", Role = "ADMIN" }, // role drift (login is case-insensitive)
                new CollaboratorSnapshot { Type = "USER", Login = "extra-user", Role = "READER" }, // extra
            ],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.Mismatch, report.Status);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Message.Contains("USER 'octocat': role mismatch", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Message.Contains("TEAM 'fixture-team' is missing in the target", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Warning && d.Message.Contains("USER 'extra-user' exists only in the target", StringComparison.Ordinal));
    }

    [Fact]
    public void User_mapping_normalizes_user_collaborators_without_changing_teams()
    {
        var source = BuildSnapshot() with
        {
            Collaborators =
            [
                new CollaboratorSnapshot { Type = "USER", Login = "source-user", Role = "WRITER" },
                new CollaboratorSnapshot { Type = "TEAM", Login = "source-team", Role = "READER" },
            ],
        };
        var target = BuildSnapshot() with
        {
            Collaborators =
            [
                new CollaboratorSnapshot { Type = "USER", Login = "target-user", Role = "WRITER" },
                new CollaboratorSnapshot { Type = "TEAM", Login = "source-team", Role = "READER" },
            ],
        };

        var report = ProjectVerifier.Compare(
            source,
            target,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-user"] = "target-user",
                ["source-team"] = "target-team",
            });

        Assert.Empty(report.Differences);
    }

    [Fact]
    public void Missing_linked_repositories_are_errors_and_extra_repositories_are_warnings()
    {
        var source = BuildSnapshot() with { LinkedRepositories = ["org/repo-a", "org/repo-b"] };
        var target = BuildSnapshot() with { LinkedRepositories = ["ORG/REPO-A", "org/repo-c"] }; // names are case-insensitive

        var report = ProjectVerifier.Compare(source, target);

        Assert.Equal(VerifyStatus.Mismatch, report.Status);
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Error && d.Message.Contains("'org/repo-b' is missing in the target", StringComparison.Ordinal));
        Assert.Contains(report.Differences, d =>
            d.Severity == VerifySeverity.Warning && d.Message.Contains("'org/repo-c' exists only in the target", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Differences, d => d.Message.Contains("repo-a", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Team_links_are_mapped_and_reported_separately_from_collaborators()
    {
        var source = BuildSnapshot() with
        {
            Collaborators = [new CollaboratorSnapshot { Type = "TEAM", Login = "project-admins", Role = "ADMIN" }],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "source-org", Slug = "platform", Name = "Platform" },
                new LinkedTeamSnapshot { Organization = "source-org", Slug = "sdk", Name = "SDK" },
            ],
        };
        var target = BuildSnapshot() with
        {
            Collaborators = [new CollaboratorSnapshot { Type = "TEAM", Login = "project-admins", Role = "READER" }],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "target-org", Slug = "engineering", Name = "Engineering" },
                new LinkedTeamSnapshot { Organization = "target-org", Slug = "extra", Name = "Extra" },
            ],
        };
        var report = ProjectVerifier.Compare(
            source,
            target,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org/platform"] = "target-org/engineering",
                ["source-org/sdk"] = "target-org/sdk",
            });

        Assert.Contains(report.Differences, difference =>
            difference.Category == "Collaborator" && difference.Message.Contains("role mismatch", StringComparison.Ordinal));
        Assert.Contains(report.Differences, difference =>
            difference.Category == "TeamLink"
            && difference.Severity == VerifySeverity.Error
            && difference.Message.Contains("target-org/sdk", StringComparison.Ordinal));
        Assert.Contains(report.Differences, difference =>
            difference.Category == "TeamLink"
            && difference.Severity == VerifySeverity.Warning
            && difference.Message.Contains("target-org/extra", StringComparison.Ordinal));
    }

    [Fact]
    public void Team_mapping_normalizes_matching_explicit_team_collaborator()
    {
        var source = BuildSnapshot() with
        {
            Collaborators = [new CollaboratorSnapshot { Type = "TEAM", Login = "platform", Role = "WRITER" }],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "source-org", Slug = "platform", Name = "Platform" },
            ],
        };
        var target = BuildSnapshot() with
        {
            Collaborators = [new CollaboratorSnapshot { Type = "TEAM", Login = "engineering", Role = "WRITER" }],
            LinkedTeams =
            [
                new LinkedTeamSnapshot { Organization = "target-org", Slug = "engineering", Name = "Engineering" },
            ],
        };

        var report = ProjectVerifier.Compare(
            source,
            target,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org/platform"] = "target-org/engineering",
            });

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Repository_mapping_normalizes_items_linked_repositories_and_workflow_ui_repositories()
    {
        var workflowUi = new WorkflowUiSnapshot { Repository = "repo", Filter = "is:open" };
        var source = BuildSnapshot() with
        {
            LinkedRepositories = ["org/repo"],
            Workflows = [BuildSnapshot().Workflows[0] with { Ui = workflowUi }],
        };
        var target = source with
        {
            Items = source.Items.Select(item => item.Repository == "org/repo" ? item with { Repository = "target-org/renamed-repo" } : item).ToList(),
            LinkedRepositories = ["target-org/renamed-repo"],
            Workflows = [source.Workflows[0] with { Ui = workflowUi with { Repository = "renamed-repo" } }],
        };

        var report = ProjectVerifier.Compare(source, target, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["org/repo"] = "target-org/renamed-repo",
        });

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Identity_mappings_normalize_view_and_workflow_filters()
    {
        var source = BuildSnapshot() with
        {
            Views =
            [
                BuildSnapshot().Views[0] with
                {
                    Filter = "assignee:old-user repo:source-org/source-repo org:source-org",
                },
            ],
            Workflows =
            [
                BuildSnapshot().Workflows[0] with
                {
                    Ui = new WorkflowUiSnapshot { Filter = "author:old-user" },
                },
            ],
        };
        var target = source with
        {
            Views =
            [
                source.Views[0] with
                {
                    Filter = "assignee:old-user_shortcode repo:target-org/target-repo org:target-org",
                },
            ],
            Workflows =
            [
                source.Workflows[0] with
                {
                    Ui = source.Workflows[0].Ui! with { Filter = "author:old-user_shortcode" },
                },
            ],
        };

        var report = ProjectVerifier.Compare(
            source,
            target,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org/source-repo"] = "target-org/target-repo",
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["old-user"] = "old-user_shortcode",
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source-org"] = "target-org",
            });

        Assert.Empty(report.Differences);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Exit_policy_fails_errors_unconditionally_and_optional_incomplete_results()
    {
        var partial = ProjectVerifier.Compare(
            BuildSnapshot() with { Fields = BuildSnapshot().Fields.Take(1).ToList() },
            BuildSnapshot());
        Assert.Equal(VerifyStatus.PartialMatch, partial.Status);
        Assert.False(partial.ShouldFail(failOnWarning: false));
        Assert.True(partial.ShouldFail(failOnWarning: true));

        var notVerified = ProjectVerifier.Compare(
            BuildSnapshot() with { Collaborators = null },
            BuildSnapshot());
        Assert.Equal(VerifyStatus.NotVerified, notVerified.Status);
        Assert.True(notVerified.ShouldFail(failOnWarning: false));

        var mismatch = ProjectVerifier.Compare(
            BuildSnapshot(),
            BuildSnapshot() with { Project = BuildSnapshot().Project with { Public = true } });
        Assert.True(mismatch.ShouldFail(failOnWarning: false));
    }

    [Fact]
    public void Added_browser_warnings_affect_counts_status_and_exit_policy()
    {
        var report = ProjectVerifier.Compare(BuildSnapshot(), BuildSnapshot())
            .WithWarnings("View", ["view scrape timed out"]);

        Assert.Equal(VerifyStatus.PartialMatch, report.Status);
        Assert.Equal(1, report.WarningCount);
        Assert.Contains(report.Differences, difference =>
            difference.Category == "View" && difference.Message == "view scrape timed out");
        Assert.True(report.ShouldFail(failOnWarning: true));
    }

    [Fact]
    public async Task Json_report_contains_the_same_status_and_counts_as_the_report()
    {
        var report = ProjectVerifier.Compare(
            BuildSnapshot(),
            BuildSnapshot() with { Views = [BuildSnapshot().Views[0] with { Ui = null }] });
        var directory = Path.Combine(Path.GetTempPath(), "ghpmv-verify-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "report.json");
        try
        {
            await VerifyReportFile.SaveAsync(report, path, TestContext.Current.CancellationToken);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

            Assert.Equal(report.Status.ToString(), document.RootElement.GetProperty("status").GetString());
            Assert.Equal(report.ErrorCount, document.RootElement.GetProperty("errorCount").GetInt32());
            Assert.Equal(report.WarningCount, document.RootElement.GetProperty("warningCount").GetInt32());
            Assert.Equal(report.NotVerifiedCount, document.RootElement.GetProperty("notVerifiedCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // ----- status updates -----

    private static StatusUpdateSnapshot StatusUpdate(
        string body,
        string status,
        string? startDate,
        string? targetDate,
        string createdAt,
        string? creator = "octocat") => new()
        {
            Body = body,
            Status = status,
            StartDate = startDate,
            TargetDate = targetDate,
            Creator = creator,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };

    private static IReadOnlyList<StatusUpdateSnapshot> SourceStatusUpdates() =>
    [
        StatusUpdate("Complete.", "COMPLETE", "2026-01-01", "2026-04-15", "2026-01-05T09:00:00Z"),
        StatusUpdate("On track.\n\n- API", "ON_TRACK", "2026-01-01", null, "2026-01-03T09:00:00Z"),
        StatusUpdate("Kickoff.", "INACTIVE", null, null, "2026-01-01T09:00:00Z"),
    ];

    /// <summary>Builds the target sequence exactly as <c>StatusUpdateImporter</c> writes it.</summary>
    private static IReadOnlyList<StatusUpdateSnapshot> ImportedStatusUpdates(IReadOnlyList<StatusUpdateSnapshot> source)
        => [.. source.Select(update => update with { Body = StatusUpdateImporter.BuildImportedBody(update) })];

    [Fact]
    public void Status_update_category_is_present_and_matches_when_sequences_align()
    {
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var target = BuildSnapshot() with { StatusUpdates = ImportedStatusUpdates(SourceStatusUpdates()) };

        var report = ProjectVerifier.Compare(source, target);

        var category = Assert.Single(report.Categories, category => category.Category == "StatusUpdate");
        Assert.Equal(VerifyStatus.Match, category.Status);
        Assert.DoesNotContain(report.Differences, difference => difference.Category == "StatusUpdate");
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Status_update_count_mismatch_is_an_error()
    {
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var imported = ImportedStatusUpdates(SourceStatusUpdates());
        var target = BuildSnapshot() with { StatusUpdates = [.. imported.Take(2)] };

        var report = ProjectVerifier.Compare(source, target);

        var difference = Assert.Single(
            report.Differences,
            difference => difference.Category == "StatusUpdate");
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Equal("status update count mismatch (source 3, target 2)", difference.Message);
        Assert.Equal(
            VerifyStatus.Mismatch,
            Assert.Single(report.Categories, category => category.Category == "StatusUpdate").Status);
    }

    [Fact]
    public void Extra_target_status_updates_are_errors()
    {
        var sourceUpdates = SourceStatusUpdates().Take(2).ToList();
        var source = BuildSnapshot() with { StatusUpdates = sourceUpdates };
        var target = BuildSnapshot() with { StatusUpdates = ImportedStatusUpdates(SourceStatusUpdates()) };

        var report = ProjectVerifier.Compare(source, target);

        var difference = Assert.Single(
            report.Differences,
            difference => difference.Category == "StatusUpdate");
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Equal("status update count mismatch (source 2, target 3)", difference.Message);
        Assert.Equal(
            VerifyStatus.Mismatch,
            Assert.Single(report.Categories, category => category.Category == "StatusUpdate").Status);
        Assert.False(report.IsMatch);
    }

    [Fact]
    public void Status_update_status_difference_is_an_error()
    {
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var imported = ImportedStatusUpdates(SourceStatusUpdates()).ToList();
        imported[1] = imported[1] with { Status = "AT_RISK" };
        var target = BuildSnapshot() with { StatusUpdates = imported };

        var report = ProjectVerifier.Compare(source, target);

        var difference = Assert.Single(
            report.Differences,
            difference => difference.Category == "StatusUpdate");
        Assert.Equal(VerifySeverity.Error, difference.Severity);
        Assert.Equal(
            "status update sequence 1: status mismatch (source ON_TRACK, target AT_RISK)",
            difference.Message);
    }

    [Fact]
    public void Status_update_start_and_target_date_differences_are_errors()
    {
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var imported = ImportedStatusUpdates(SourceStatusUpdates()).ToList();
        imported[0] = imported[0] with { StartDate = "2026-02-02" };
        imported[1] = imported[1] with { TargetDate = "2026-09-09" };
        var target = BuildSnapshot() with { StatusUpdates = imported };

        var report = ProjectVerifier.Compare(source, target);

        var messages = report.Differences
            .Where(difference => difference.Category == "StatusUpdate")
            .Select(difference => difference.Message)
            .ToList();
        Assert.Equal(
            ["status update sequence 0: start date mismatch", "status update sequence 1: target date mismatch"],
            messages);
        Assert.All(
            report.Differences.Where(difference => difference.Category == "StatusUpdate"),
            difference => Assert.Equal(VerifySeverity.Error, difference.Severity));

        // Sequence 2 has null start and target dates on both sides and produces nothing.
        Assert.DoesNotContain(messages, message => message.Contains("sequence 2", StringComparison.Ordinal));
    }

    [Fact]
    public void Status_update_body_with_imported_attribution_note_matches_the_original()
    {
        // The target carries exactly what StatusUpdateImporter writes on import; this is
        // the single place the Verify -> Import attribution contract is asserted.
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var target = BuildSnapshot() with { StatusUpdates = ImportedStatusUpdates(SourceStatusUpdates()) };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference => difference.Category == "StatusUpdate");
        Assert.StartsWith(
            "> _Originally created by @octocat on 2026-01-05T09:00:00Z._",
            target.StatusUpdates![0].Body,
            StringComparison.Ordinal);
        Assert.EndsWith("Complete.", target.StatusUpdates[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_update_body_without_the_attribution_note_is_an_error()
    {
        // A target body equal to the raw source body means the note was lost on import.
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var target = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };

        var report = ProjectVerifier.Compare(source, target);

        var differences = report.Differences
            .Where(difference => difference.Category == "StatusUpdate")
            .ToList();
        Assert.Equal(3, differences.Count);
        Assert.All(differences, difference =>
        {
            Assert.Equal(VerifySeverity.Error, difference.Severity);
            Assert.EndsWith(
                ": body mismatch (including original creator/time attribution)",
                difference.Message,
                StringComparison.Ordinal);
        });
        Assert.Equal(
            [
                "status update sequence 0: body mismatch (including original creator/time attribution)",
                "status update sequence 1: body mismatch (including original creator/time attribution)",
                "status update sequence 2: body mismatch (including original creator/time attribution)",
            ],
            differences.Select(difference => difference.Message));
    }

    [Fact]
    public void Status_update_creator_and_created_at_are_not_compared()
    {
        // GitHub attributes imported updates to the importing token at import time, so
        // the target's own creator/createdAt/updatedAt are deliberately excluded.
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var target = BuildSnapshot() with
        {
            StatusUpdates = [.. ImportedStatusUpdates(SourceStatusUpdates()).Select(update => update with
            {
                Creator = "importer-bot",
                CreatedAt = "2030-12-31T23:59:59Z",
                UpdatedAt = "2030-12-31T23:59:59Z",
            })],
        };

        var report = ProjectVerifier.Compare(source, target);

        Assert.DoesNotContain(report.Differences, difference => difference.Category == "StatusUpdate");
        Assert.Equal(
            VerifyStatus.Match,
            Assert.Single(report.Categories, category => category.Category == "StatusUpdate").Status);
        Assert.True(report.IsMatch);
    }

    [Fact]
    public void Status_update_category_rolls_up_to_mismatch_on_any_error()
    {
        var source = BuildSnapshot() with { StatusUpdates = SourceStatusUpdates() };
        var imported = ImportedStatusUpdates(SourceStatusUpdates()).ToList();
        imported[2] = imported[2] with { Status = "OFF_TRACK" };
        var target = BuildSnapshot() with { StatusUpdates = imported };

        var report = ProjectVerifier.Compare(source, target);

        var category = Assert.Single(report.Categories, category => category.Category == "StatusUpdate");
        Assert.Equal(VerifyStatus.Mismatch, category.Status);
        Assert.False(report.IsMatch);
        Assert.Equal(VerifyStatus.Mismatch, report.Status);
        Assert.Equal(1, report.ErrorCount);
        Assert.True(report.ShouldFail(failOnWarning: false));

        // Every other category stays clean, proving the rollup is category-scoped.
        Assert.All(
            report.Categories.Where(other => other.Category != "StatusUpdate"),
            other => Assert.Equal(VerifyStatus.Match, other.Status));
    }
}

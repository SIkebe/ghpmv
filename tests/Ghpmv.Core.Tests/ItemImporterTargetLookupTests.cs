using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;

namespace Ghpmv.Core.Tests;

public sealed class ItemImporterTargetLookupTests
{
    private const string ProjectId = "PVT_project";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly ImportResult Target = new()
    {
        ProjectId = ProjectId,
        ProjectNumber = 1,
        Url = "https://github.com/orgs/target/projects/1",
        Outcome = ProjectImportOutcome.Updated,
        FieldIds = new Dictionary<string, string>(),
        OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
        IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
    };

    [Fact]
    public async Task Draft_recovery_ignores_identical_draft_added_externally_by_another_creator()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-lookup-").FullName;
        try
        {
            var handler = new Handler();
            handler.OnDraftCreate = (title, body) =>
            {
                if (handler.DraftCreates == 1)
                {
                    handler.Drafts.Add(("PVTI_c0", title, body, Handler.ViewerId));
                    // Another user adds an identical Draft after the run's single baseline scan.
                    handler.Drafts.Add(("PVTI_external", title, body, "U_other"));
                    return "PVTI_c0";
                }

                // The create is applied but its response is lost.
                handler.Drafts.Add(("PVTI_c1", title, body, Handler.ViewerId));
                throw new HttpRequestException("Response ended prematurely.");
            };
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = new ItemImporter(client);
            var snapshot = Snapshot(Draft(0, "Same"), Draft(1, "Same"));

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(snapshot, Target, directory, Token));

            // Draft creates share one baseline scan per run; the external Draft is not in that baseline.
            Assert.Equal(1, handler.ProjectScans);
            var pending = Assert.Single((await ImportLog.LoadAsync(directory, Token))!.PendingDrafts).Value;
            Assert.Empty(pending.ExistingItemIds);
            Assert.Equal(Handler.ViewerId, pending.CreatorId);

            await importer.ImportAsync(snapshot, Target, directory, Token);

            var completed = await ImportLog.LoadAsync(directory, Token);
            Assert.NotNull(completed);
            Assert.Equal("PVTI_c0", completed.Items["0"]);
            Assert.Equal("PVTI_c1", completed.Items["1"]);
            Assert.Empty(completed.PendingDrafts);
            Assert.Equal(2, handler.DraftCreates);
            Assert.Equal(2, handler.ProjectScans);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Content_membership_baseline_pages_archived_items_and_ignores_other_projects()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-lookup-").FullName;
        try
        {
            var handler = new Handler();
            handler.Memberships.Add(("PVTI_other", "PVT_other"));
            handler.Memberships.Add(("PVTI_archived", ProjectId));
            handler.OnContentAdd = () =>
            {
                handler.Memberships.Add(("PVTI_new", ProjectId));
                throw new HttpRequestException("Response ended prematurely.");
            };
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = ContentImporter(client);
            var snapshot = Snapshot(Issue(0));

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(snapshot, Target, directory, Token));
            var pending = Assert.Single((await ImportLog.LoadAsync(directory, Token))!.PendingContents).Value;
            Assert.Equal(["PVTI_archived"], pending.ExistingItemIds);

            await importer.ImportAsync(snapshot, Target, directory, Token);

            var completed = await ImportLog.LoadAsync(directory, Token);
            Assert.NotNull(completed);
            Assert.Equal("PVTI_new", completed.Items["0"]);
            Assert.Equal(1, handler.ContentAdds);
            Assert.Equal(0, handler.ProjectScans);
            Assert.True(handler.MembershipPages >= 4, "Each membership lookup must follow pagination.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Unreadable_membership_scans_target_and_keeps_hidden_target_item_in_baseline()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-lookup-").FullName;
        try
        {
            var handler = new Handler();
            handler.Memberships.Add(("PVTI_hidden", ProjectId));
            handler.HiddenMembershipIds.Add("PVTI_hidden");
            handler.OnContentAdd = () =>
            {
                handler.Memberships.Add(("PVTI_new", ProjectId));
                throw new HttpRequestException("Response ended prematurely.");
            };
            var progress = new List<string>();
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = ContentImporter(client);
            importer.OnProgress = progress.Add;
            var snapshot = Snapshot(Issue(0));

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(snapshot, Target, directory, Token));
            var pending = Assert.Single((await ImportLog.LoadAsync(directory, Token))!.PendingContents).Value;
            Assert.Equal(["PVTI_hidden"], pending.ExistingItemIds);

            await importer.ImportAsync(snapshot, Target, directory, Token);

            var completed = await ImportLog.LoadAsync(directory, Token);
            Assert.NotNull(completed);
            Assert.Equal("PVTI_new", completed.Items["0"]);
            Assert.Equal(1, handler.ContentAdds);
            Assert.True(handler.ProjectScans >= 2, "Each lookup with an unreadable membership must scan the target.");
            Assert.Contains(progress, message => message.Contains("not readable", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Membership_lookup_failure_stops_without_scanning_or_creating()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-lookup-").FullName;
        try
        {
            var handler = new Handler { MembershipForbidden = true };
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => ContentImporter(client).ImportAsync(Snapshot(Issue(0)), Target, directory, Token));

            Assert.Equal(0, handler.ProjectScans);
            Assert.Equal(0, handler.ContentAdds);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ItemImporter ContentImporter(GitHubGraphQLClient client) => new(client)
    {
        RepositoryMapping = new Dictionary<string, string> { ["source/repo"] = "target/repo" },
    };

    private static ItemSnapshot Draft(int position, string title) => new()
    {
        Type = "DRAFT_ISSUE",
        Position = position,
        IsArchived = false,
        Draft = new DraftIssueSnapshot { Title = title, Body = "Body", Assignees = [] },
        FieldValues = [],
    };

    private static ItemSnapshot Issue(int position) => new()
    {
        Type = "ISSUE",
        Position = position,
        IsArchived = false,
        Repository = "source/repo",
        Number = position + 1,
        FieldValues = [],
    };

    private static ProjectSnapshot Snapshot(params ItemSnapshot[] items) => new()
    {
        SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
        StatusUpdates = [],
        LinkedRepositories = [],
        LinkedTeams = [],
        Project = new ProjectInfoSnapshot { Title = "Project", Public = false, Closed = false, Template = false },
        Fields = [],
        Views = [],
        Workflows = [],
        Items = items,
    };

    private sealed class Handler : HttpMessageHandler
    {
        public const string ViewerId = "U_viewer";

        public List<(string Id, string Title, string Body, string CreatorId)> Drafts { get; } = [];
        public List<(string Id, string ProjectId)> Memberships { get; } = [];
        public HashSet<string> HiddenMembershipIds { get; } = [];
        public Func<string, string, string>? OnDraftCreate { get; set; }
        public Action? OnContentAdd { get; set; }
        public bool MembershipForbidden { get; init; }
        public int ProjectScans { get; private set; }
        public int MembershipPages { get; private set; }
        public int DraftCreates { get; private set; }
        public int ContentAdds { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var query = document.RootElement.GetProperty("query").GetString()!;
            var variables = document.RootElement.GetProperty("variables");
            var after = variables.ValueKind == JsonValueKind.Object
                && variables.TryGetProperty("after", out var cursor) && cursor.ValueKind == JsonValueKind.String
                ? cursor.GetString()
                : null;

            if (query.Contains("projectItems(first: 100", StringComparison.Ordinal))
            {
                MembershipPages++;
                if (MembershipForbidden)
                {
                    return Json("""{"data":null,"errors":[{"type":"FORBIDDEN","message":"Resource not accessible by integration"}]}""");
                }

                // One membership per page so that pagination is exercised.
                var offset = after is null ? 0 : int.Parse(after, CultureInfo.InvariantCulture);
                var page = Memberships.Skip(offset).Take(1)
                    .Select(membership => HiddenMembershipIds.Contains(membership.Id)
                        ? null
                        : (object)new { id = membership.Id, project = new { id = membership.ProjectId } })
                    .ToArray();
                var next = offset + page.Length;
                return Data(new
                {
                    node = new
                    {
                        projectItems = new
                        {
                            nodes = page,
                            pageInfo = new { hasNextPage = next < Memberships.Count, endCursor = next.ToString(CultureInfo.InvariantCulture) },
                        },
                    },
                });
            }

            if (query.Contains("items(first: 100", StringComparison.Ordinal))
            {
                ProjectScans++;
                var nodes = Drafts.Select(draft => (object)new
                {
                    id = draft.Id,
                    type = "DRAFT_ISSUE",
                    content = new { title = draft.Title, body = draft.Body, creator = new { id = draft.CreatorId } },
                }).Concat(Memberships.Where(membership => membership.ProjectId == ProjectId).Select(membership => (object)new
                {
                    id = membership.Id,
                    type = "ISSUE",
                    content = new { id = "I_content" },
                })).ToArray();
                return Data(new { node = new { items = new { nodes, pageInfo = new { hasNextPage = false, endCursor = (string?)null } } } });
            }

            if (query.Contains("viewer { id }", StringComparison.Ordinal))
            {
                return Data(new { viewer = new { id = ViewerId } });
            }

            if (query.Contains("issueOrPullRequest", StringComparison.Ordinal))
            {
                return Data(new { repository = new { issueOrPullRequest = new { id = "I_content" } } });
            }

            if (query.Contains("addProjectV2DraftIssue", StringComparison.Ordinal))
            {
                DraftCreates++;
                var id = OnDraftCreate!(variables.GetProperty("title").GetString()!, variables.GetProperty("body").GetString()!);
                return Data(new { addProjectV2DraftIssue = new { projectItem = new { id } } });
            }

            if (query.Contains("addProjectV2ItemById", StringComparison.Ordinal))
            {
                ContentAdds++;
                OnContentAdd?.Invoke();
                var id = $"PVTI_add{ContentAdds}";
                Memberships.Add((id, ProjectId));
                return Data(new { addProjectV2ItemById = new { item = new { id } } });
            }

            if (query.Contains("updateProjectV2ItemPosition", StringComparison.Ordinal))
            {
                return Data(new { updateProjectV2ItemPosition = new { clientMutationId = "position" } });
            }

            throw new InvalidOperationException($"Unexpected GraphQL operation: {query}");
        }

        private static HttpResponseMessage Data(object data) => Json(JsonSerializer.Serialize(new { data }));

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}

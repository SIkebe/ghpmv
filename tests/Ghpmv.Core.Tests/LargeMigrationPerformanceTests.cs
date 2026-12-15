using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;
using Microsoft.Data.Sqlite;

namespace Ghpmv.Core.Tests;

public sealed class LargeMigrationPerformanceTests(ITestOutputHelper output)
{
    private const int TailSize = 3;
    private const int PageSize = 100;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ImportResult Target = new()
    {
        ProjectId = "PVT_target",
        ProjectNumber = 1,
        Url = "https://example.test/orgs/target/projects/1",
        Outcome = ProjectImportOutcome.Created,
        FieldIds = new Dictionary<string, string>(),
        OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
        IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
    };

    [Theory]
    [InlineData(1_000, false)]
    [InlineData(5_000, false)]
    [InlineData(10_000, false)]
    [InlineData(1_000, true)]
    [InlineData(5_000, true)]
    [InlineData(10_000, true)]
    public async Task Tail_import_has_bounded_work_and_completed_resume_does_no_remote_or_durable_work(
        int itemCount, bool draft)
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-scale-").FullName;
        try
        {
            using var lease = ResumeStateStore.AcquireOperationLease(directory);
            var snapshot = CreateSnapshot(itemCount, draft);
            await SeedCompletedPrefixAsync(snapshot, directory);
            InstallWriteMeter(directory);
            using var handler = new ScaleHandler(itemCount, draft);
            using var client = new GitHubGraphQLClient(
                "synthetic-token", new Uri("https://example.test/graphql"), handler, (_, _) => Task.CompletedTask);
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string> { ["source/repo"] = "target/repo" },
            };

            var result = await importer.ImportAsync(snapshot, Target, directory, Token);

            Assert.Empty(result.Warnings);
            Assert.Equal(TailSize, result.Created);
            Assert.Equal(itemCount - TailSize, result.AlreadyComplete);
            Assert.Equal(0, result.Resumed);
            Assert.Equal(0, result.Skipped);
            Assert.Equal(itemCount, handler.ItemCount);
            Assert.Equal(TailSize, handler.Creates);
            Assert.Equal(TailSize - 1, handler.Positions);
            Assert.Equal(1, handler.Archives);
            // Upper budgets, not a required scan count. Drafts read one baseline per run;
            // Issue/PR membership lookups never enumerate the target.
            Assert.InRange(handler.PageRequests, 0, draft ? (itemCount + PageSize - 1) / PageSize : TailSize);
            Assert.InRange(handler.ReturnedNodes, 0, draft ? itemCount : TailSize);
            Assert.InRange(handler.Requests, TailSize, handler.PageRequests + TailSize * 4);
            var writes = ReadWriteMeter(directory);
            Assert.InRange(writes.Checkpoints, 1, TailSize * 5);
            Assert.InRange(writes.PayloadBytes, 1, TailSize * 5L * 1_024);
            Assert.InRange(writes.EntryWrites, TailSize, TailSize * 8);
            await AssertDurableCompletionAsync(snapshot, directory);

            output.WriteLine(
                $"items={itemCount}, draft={draft}, tail={TailSize}, requests={handler.Requests}, " +
                $"pages={handler.PageRequests}, nodes={handler.ReturnedNodes}, " +
                $"checkpoints={writes.Checkpoints}, logicalPayloadBytes={writes.PayloadBytes}");

            var requestsBeforeResume = handler.Requests;
            var resumed = await importer.ImportAsync(snapshot, Target, directory, Token);

            Assert.Empty(resumed.Warnings);
            Assert.Equal(itemCount, resumed.AlreadyComplete);
            Assert.Equal(0, resumed.Created);
            Assert.Equal(0, resumed.Resumed);
            Assert.Equal(0, resumed.Skipped);
            Assert.Equal(requestsBeforeResume, handler.Requests);
            Assert.Equal(writes, ReadWriteMeter(directory));
            await AssertDurableCompletionAsync(snapshot, directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task Fresh_draft_import_reads_and_writes_the_baseline_only_once(int existing)
    {
        const int count = 101;
        var directory = Directory.CreateTempSubdirectory("ghpmv-scale-").FullName;
        try
        {
            using var lease = ResumeStateStore.AcquireOperationLease(directory);
            using var handler = new ScaleHandler(count, draft: true, newItems: count, existingDrafts: existing);
            using var client = new GitHubGraphQLClient("token", null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateSnapshot(count, draft: true);
            await InitializeMeterAsync(snapshot, directory);
            var result = await new ItemImporter(client).ImportAsync(snapshot, Target, directory, Token);

            Assert.Equal(count, result.Created);
            Assert.Equal(1, handler.PageRequests);
            Assert.Equal(existing, handler.ReturnedNodes);
            Assert.InRange(handler.Requests, count, 2 * count + 2);
            var writes = ReadWriteMeter(directory);
            Assert.Equal(1, writes.Baselines);
            Assert.InRange(writes.PayloadBytes, 1, count * 4_096L + existing * 32);
            output.WriteLine($"drafts={count}, baseline={existing}, checkpoints={writes.Checkpoints}, logicalPayloadBytes={writes.PayloadBytes}");
            await AssertDurableCompletionAsync(snapshot, directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Issue/PR baselines use content-scoped membership lookups instead of target scans.
    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(400)]
    public async Task Entirely_new_issue_import_has_linear_remote_work(int itemCount)
    {
        const bool draft = false;
        var directory = Directory.CreateTempSubdirectory("ghpmv-scale-new-").FullName;
        try
        {
            using var lease = ResumeStateStore.AcquireOperationLease(directory);
            var snapshot = CreateSnapshot(itemCount, draft);
            await InitializeMeterAsync(snapshot, directory);
            using var handler = new ScaleHandler(itemCount, draft, newItems: itemCount);
            using var client = new GitHubGraphQLClient(
                "synthetic-token", new Uri("https://example.test/graphql"), handler, (_, _) => Task.CompletedTask);
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string> { ["source/repo"] = "target/repo" },
            };

            var result = await importer.ImportAsync(snapshot, Target, directory, Token);

            Assert.Empty(result.Warnings);
            Assert.Equal(itemCount, result.Created);
            Assert.Equal(itemCount, handler.Creates);
            Assert.Equal(itemCount, handler.ItemCount);
            // A per-item full target scan returns 0 + 1 + ... + (N - 1) nodes; these budgets reject it.
            Assert.InRange(handler.PageRequests, 0, itemCount);
            Assert.Equal(0, handler.ReturnedNodes);
            Assert.InRange(handler.Requests, itemCount, 4 * itemCount);
            await AssertDurableCompletionAsync(snapshot, directory);
            var writes = ReadWriteMeter(directory);
            Assert.InRange(writes.EntryWrites, itemCount, itemCount * 8);
            Assert.InRange(writes.PayloadBytes, 1, itemCount * 4_096L);
            output.WriteLine($"newItems={itemCount}, requests={handler.Requests}, pages={handler.PageRequests}, nodes={handler.ReturnedNodes}, checkpoints={writes.Checkpoints}, logicalPayloadBytes={writes.PayloadBytes}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ProjectSnapshot CreateSnapshot(int count, bool draft) => new()
    {
        SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
        Project = new() { Title = "Scale fixture", Public = false, Closed = false, Template = false },
        Fields = [],
        Views = [],
        Workflows = [],
        StatusUpdates = [],
        LinkedRepositories = [],
        LinkedTeams = [],
        Items = Enumerable.Range(0, count).Select(index => new ItemSnapshot
        {
            Type = draft ? "DRAFT_ISSUE" : index % 2 == 0 ? "ISSUE" : "PULL_REQUEST",
            Position = index,
            IsArchived = index == count - 1,
            Repository = draft ? null : "source/repo",
            Number = draft ? null : index + 1,
            Draft = draft ? new() { Title = $"Draft {index}", Body = "Body", Assignees = [] } : null,
            FieldValues = [],
        }).ToArray(),
    };

    private static async Task SeedCompletedPrefixAsync(ProjectSnapshot snapshot, string directory)
    {
        var log = new ImportLog
        {
            ProjectId = Target.ProjectId,
            SourceSnapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot),
        };
        foreach (var item in snapshot.Items.Take(snapshot.Items.Count - TailSize))
        {
            log.Items[Key(item.Position)] = ItemId(item.Position);
            log.ItemStates[StateKey(item)] = new()
            {
                TargetItemId = ItemId(item.Position),
                TargetContentIdentity = item.Draft is not null
                    ? "DRAFT_ISSUE:assignees:"
                    : $"{item.Type}:target/repo:{item.Number}",
                FieldValuesApplied = true,
                PositionApplied = true,
                ArchiveApplied = true,
            };
        }
        await log.SaveAsync(directory, Token);
    }

    private static async Task AssertDurableCompletionAsync(ProjectSnapshot snapshot, string directory)
    {
        var log = await ImportLog.LoadAsync(directory, Token);
        Assert.NotNull(log);
        Assert.Equal(snapshot.Items.Count, log.Items.Count);
        Assert.Equal(snapshot.Items.Count, log.ItemStates.Count);
        Assert.Empty(log.PendingContents);
        Assert.Empty(log.PendingDrafts);
        foreach (var item in snapshot.Items)
        {
            Assert.Equal(ItemId(item.Position), log.Items[Key(item.Position)]);
            var state = log.ItemStates[StateKey(item)];
            Assert.Equal(ItemId(item.Position), state.TargetItemId);
            Assert.True(state.FieldValuesApplied);
            Assert.True(state.PositionApplied);
            Assert.True(state.ArchiveApplied);
        }
    }

    private static string Key(int index) => index.ToString(CultureInfo.InvariantCulture);
    private static string ItemId(int index) => $"PVTI_{Key(index)}";
    private static string StateKey(ItemSnapshot item) => item.Draft is not null
        ? $"DRAFT_ISSUE:{item.Draft.Title}:{item.Draft.Body}:::position:{Key(item.Position)}"
        : $"{item.Type}:{item.Repository}:{item.Number}:position:{Key(item.Position)}";

    private static SqliteConnection OpenDatabase(string directory)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, ResumeStateStore.FileName),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static async Task InitializeMeterAsync(ProjectSnapshot snapshot, string directory)
    {
        await new ImportLog
        {
            ProjectId = Target.ProjectId,
            SourceSnapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot),
        }.SaveAsync(directory, Token);
        InstallWriteMeter(directory);
    }

    private static void InstallWriteMeter(string directory)
    {
        using var connection = OpenDatabase(directory);
        using var command = connection.CreateCommand();
        // Observe actual committed payloads without changing production persistence or counting fixture setup.
        command.CommandText = """
            CREATE TABLE scale_writes (checkpoints INTEGER, payload_bytes INTEGER, entries INTEGER, baselines INTEGER);
            INSERT INTO scale_writes VALUES (0, 0, 0, 0);
            CREATE TRIGGER scale_insert AFTER INSERT ON resume_logs
            WHEN NEW.name = 'import-log.json'
            BEGIN
                UPDATE scale_writes SET checkpoints = checkpoints + 1,
                    payload_bytes = payload_bytes + length(CAST(NEW.payload AS BLOB));
            END;
            CREATE TRIGGER scale_update AFTER UPDATE ON resume_logs
            WHEN NEW.name = 'import-log.json'
            BEGIN
                UPDATE scale_writes SET checkpoints = checkpoints + 1,
                    payload_bytes = payload_bytes + length(CAST(NEW.payload AS BLOB));
            END;
            """;
        command.ExecuteNonQuery();
        foreach (var operation in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            var row = operation == "DELETE" ? "OLD" : "NEW";
            command.CommandText = $"""
                CREATE TRIGGER entry_{operation} AFTER {operation} ON item_entries
                BEGIN
                    UPDATE scale_writes SET entries = entries + 1,
                        payload_bytes = payload_bytes + length(CAST({row}.section || {row}.key ||
                            {row}.payload || coalesce({row}.baseline_id, '') AS BLOB));
                END;
                CREATE TRIGGER baseline_{operation} AFTER {operation} ON draft_baselines
                BEGIN
                    UPDATE scale_writes SET baselines = baselines + 1,
                        payload_bytes = payload_bytes + length(CAST({row}.id || {row}.payload AS BLOB));
                END;
                """;
            command.ExecuteNonQuery();
        }
    }

    private static (long Checkpoints, long PayloadBytes, long EntryWrites, long Baselines) ReadWriteMeter(string directory)
    {
        using var connection = OpenDatabase(directory);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoints, payload_bytes, entries, baselines FROM scale_writes;";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private sealed class ScaleHandler(int count, bool draft, int newItems = TailSize, int existingDrafts = 0) : HttpMessageHandler
    {
        private readonly List<int> items = Enumerable.Range(-existingDrafts, count - newItems + existingDrafts).ToList();
        public int ItemCount => items.Count;
        public int Requests { get; private set; }
        public int PageRequests { get; private set; }
        public long ReturnedNodes { get; private set; }
        public int Creates { get; private set; }
        public int Positions { get; private set; }
        public int Archives { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.True(Requests <= newItems * (4 + (draft ? (count + PageSize - 1) / PageSize : 0)),
                "API request budget exceeded; stopping the synthetic workload.");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var query = body.RootElement.GetProperty("query").GetString()!;
            body.RootElement.TryGetProperty("variables", out var variables);
            object data;
            if (query.Contains("projectItems(first:", StringComparison.Ordinal))
            {
                Assert.False(draft);
                Assert.Contains("includeArchived: true", query, StringComparison.Ordinal);
                Assert.Contains("... on Issue", query, StringComparison.Ordinal);
                Assert.Contains("... on PullRequest", query, StringComparison.Ordinal);
                var index = int.Parse(variables.GetProperty("contentId").GetString()!["CONTENT_".Length..], CultureInfo.InvariantCulture);
                Assert.InRange(index, count - newItems, count - 1);
                PageRequests++;
                var page = items.Contains(index)
                    ? new[] { new { id = ItemId(index), project = new { id = Target.ProjectId } } }
                    : [];
                ReturnedNodes += page.Length;
                data = new { node = new { projectItems = new { nodes = page, pageInfo = new { hasNextPage = false, endCursor = (string?)null } } } };
            }
            else if (query.Contains("viewer { id }", StringComparison.Ordinal))
            {
                data = new { viewer = new { id = "U_sender" } };
            }
            else if (query.Contains("items(first:", StringComparison.Ordinal))
            {
                Assert.Contains("archivedStates: [ARCHIVED, NOT_ARCHIVED]", query, StringComparison.Ordinal);
                var match = Regex.Match(query, @"items\(first:\s*(\d+)", RegexOptions.CultureInvariant);
                var pageSize = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                Assert.InRange(pageSize, 1, PageSize);
                var offset = variables.TryGetProperty("after", out var after) && after.ValueKind == JsonValueKind.String
                    ? int.Parse(after.GetString()!, CultureInfo.InvariantCulture)
                    : 0;
                Assert.InRange(offset, 0, items.Count);
                var page = items.Skip(offset).Take(pageSize).Select(index => new
                {
                    id = ItemId(index),
                    type = draft ? "DRAFT_ISSUE" : index % 2 == 0 ? "ISSUE" : "PULL_REQUEST",
                    content = new { id = $"CONTENT_{Key(index)}", title = $"Draft {index}", body = "Body" },
                }).ToArray();
                PageRequests++;
                ReturnedNodes += page.Length;
                Assert.True(ReturnedNodes <= (draft ? (long)TailSize * count : newItems), "Target enumeration work budget exceeded.");
                var next = offset + page.Length;
                data = new
                {
                    node = new
                    {
                        items = new
                        {
                            nodes = page,
                            pageInfo = new { hasNextPage = next < items.Count, endCursor = Key(next) },
                        },
                    },
                };
            }
            else if (query.Contains("issueOrPullRequest(number:", StringComparison.Ordinal))
            {
                var index = variables.GetProperty("number").GetInt32() - 1;
                Assert.InRange(index, count - newItems, count - 1);
                data = new { repository = new { issueOrPullRequest = new { id = $"CONTENT_{Key(index)}" } } };
            }
            else if (query.Contains("addProjectV2ItemById(", StringComparison.Ordinal)
                || query.Contains("addProjectV2DraftIssue(", StringComparison.Ordinal))
            {
                var index = draft
                    ? int.Parse(variables.GetProperty("title").GetString()!["Draft ".Length..], CultureInfo.InvariantCulture)
                    : int.Parse(variables.GetProperty("contentId").GetString()!["CONTENT_".Length..], CultureInfo.InvariantCulture);
                Assert.InRange(index, count - newItems, count - 1);
                Assert.DoesNotContain(index, items);
                items.Add(index);
                Creates++;
                data = draft
                    ? (object)new { addProjectV2DraftIssue = new { projectItem = new { id = ItemId(index) } } }
                    : new { addProjectV2ItemById = new { item = new { id = ItemId(index) } } };
            }
            else if (query.Contains("updateProjectV2ItemPosition(", StringComparison.Ordinal))
            {
                var index = count - newItems + Positions;
                Assert.Equal(ItemId(index), variables.GetProperty("itemId").GetString());
                Assert.Equal(index == 0 ? null : ItemId(index - 1), variables.GetProperty("afterId").GetString());
                Positions++;
                data = new { updateProjectV2ItemPosition = new { clientMutationId = "positioned" } };
            }
            else if (query.Contains("archiveProjectV2Item(", StringComparison.Ordinal))
            {
                Assert.Equal(ItemId(count - 1), variables.GetProperty("itemId").GetString());
                Archives++;
                data = new { archiveProjectV2Item = new { item = new { id = ItemId(count - 1) } } };
            }
            else
            {
                throw new InvalidOperationException($"Unexpected GraphQL operation: {query}");
            }
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { data }), Encoding.UTF8, "application/json"),
            };
        }
    }
}

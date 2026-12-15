using System.Net;
using System.Text;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;

namespace Ghpmv.Core.Tests;

/// <summary>Pure-logic tests for <see cref="ItemImporter"/> (draft attribution note) and <see cref="ImportLog"/> persistence.</summary>
public class ItemImporterLogicTests
{
    private static DraftIssueSnapshot Draft(string? body = null, string? creator = null, string? createdAt = null) => new()
    {
        Title = "Draft",
        Body = body,
        Creator = creator,
        CreatedAt = createdAt,
        Assignees = [],
    };

    [Fact]
    public void BuildDraftBody_prepends_creator_and_date()
    {
        var body = ItemImporter.BuildDraftBody(Draft(body: "Original body.", creator: "octocat", createdAt: "2026-07-01T12:34:56Z"));

        Assert.Equal("> _Originally created by @octocat on 2026-07-01T12:34:56Z._\n\nOriginal body.", body);
    }

    [Fact]
    public void BuildDraftBody_with_creator_only()
    {
        var body = ItemImporter.BuildDraftBody(Draft(body: "Body", creator: "octocat"));

        Assert.Equal("> _Originally created by @octocat._\n\nBody", body);
    }

    [Fact]
    public void BuildDraftBody_with_date_only()
    {
        var body = ItemImporter.BuildDraftBody(Draft(body: "Body", createdAt: "2026-07-01T00:00:00Z"));

        Assert.Equal("> _Originally created on 2026-07-01T00:00:00Z._\n\nBody", body);
    }

    [Fact]
    public void BuildDraftBody_returns_body_unchanged_without_attribution()
    {
        Assert.Equal("Body", ItemImporter.BuildDraftBody(Draft(body: "Body")));
        Assert.Null(ItemImporter.BuildDraftBody(Draft()));
    }

    [Fact]
    public void BuildDraftBody_returns_only_the_note_when_body_is_empty()
    {
        var body = ItemImporter.BuildDraftBody(Draft(creator: "octocat", createdAt: "2026-07-01T00:00:00Z"));

        Assert.Equal("> _Originally created by @octocat on 2026-07-01T00:00:00Z._", body);
    }

    [Fact]
    public async Task Import_synchronizes_present_and_absent_issue_field_values()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-multi-select-").FullName;
        try
        {
            using var handler = new StubHandler(
                """{"data":{"repository":{"issueOrPullRequest":{"id":"I_target"}}}}""",
                """{"data":{"node":{"projectItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""",
                """{"data":{"addProjectV2ItemById":{"item":{"id":"PVTI_target"}}}}""",
                """{"data":{"repository":{"issueOrPullRequest":{"id":"I_target"}}}}""",
                """{"data":{"setIssueFieldValue":{"issue":{"id":"I_target"}}}}""",
                """{"data":{"updateProjectV2ItemFieldValue":{"projectV2Item":{"id":"PVTI_target"}}}}""",
                """{"data":{"updateProjectV2ItemPosition":{"clientMutationId":"positioned"}}}""");
            using var client = new GitHubGraphQLClient(
                "dummy-token",
                new Uri("https://example.test/graphql"),
                handler,
                delayAsync: null);
            var snapshot = new ProjectSnapshot
            {
                SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
                StatusUpdates = [],
                LinkedRepositories = [],
                LinkedTeams = [],
                Project = new ProjectInfoSnapshot { Title = "Roadmap", Public = false, Closed = false, Template = false },
                Fields =
                [
                    new FieldSnapshot
                    {
                        Name = "Teams",
                        DataType = "TEXT",
                    },
                    new FieldSnapshot
                    {
                        Name = "Teams",
                        DataType = "MULTI_SELECT",
                        IssueField = new IssueFieldConfigurationSnapshot { Visibility = "ALL" },
                    },
                    new FieldSnapshot
                    {
                        Name = "Areas",
                        DataType = "MULTI_SELECT",
                        IssueField = new IssueFieldConfigurationSnapshot { Visibility = "ALL" },
                    },
                ],
                Views = [],
                Workflows = [],
                Items =
                [
                    new ItemSnapshot
                    {
                        Type = "ISSUE",
                        Position = 0,
                        IsArchived = false,
                        Repository = "source/repo",
                        Number = 7,
                        FieldValues =
                        [
                            new FieldValueSnapshot
                            {
                                FieldName = "Teams",
                                IsIssueField = false,
                                Text = "Project notes",
                            },
                            new FieldValueSnapshot
                            {
                                FieldName = "Teams",
                                IsIssueField = true,
                                MultiSelectOptionNames = ["Platform", "SDK"],
                            },
                        ],
                    },
                ],
            };
            var target = new ImportResult
            {
                ProjectId = "PVT_target",
                ProjectNumber = 7,
                Url = "https://github.com/orgs/target/projects/7",
                Outcome = ProjectImportOutcome.Created,
                FieldIds = new Dictionary<string, string> { ["Teams"] = "PVTF_teams" },
                OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                IssueFieldIds = new Dictionary<string, string>
                {
                    ["Teams"] = "IFM_teams",
                    ["Areas"] = "IFM_areas",
                },
                IssueFieldOptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    ["Teams"] = new Dictionary<string, string>
                    {
                        ["Platform"] = "IFO_platform",
                        ["SDK"] = "IFO_sdk",
                    },
                },
            };
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>
                {
                    ["source/repo"] = "target/repo",
                },
            };

            var result = await importer.ImportAsync(
                snapshot,
                target,
                directory,
                TestContext.Current.CancellationToken);

            Assert.Empty(result.Warnings);
            var requests = handler.RequestBodies
                .Where(body => body.Contains("setIssueFieldValue", StringComparison.Ordinal))
                .ToArray();
            var request = Assert.Single(requests);
            using var document = JsonDocument.Parse(request);
            var issueFieldInputs = document.RootElement
                .GetProperty("variables")
                .GetProperty("issueFields");
            Assert.Equal(2, issueFieldInputs.GetArrayLength());
            var setIssueField = issueFieldInputs[0];
            Assert.Equal("IFM_teams", setIssueField.GetProperty("fieldId").GetString());
            Assert.Equal(
                ["IFO_platform", "IFO_sdk"],
                setIssueField.GetProperty("multiSelectOptionIds").EnumerateArray().Select(id => id.GetString()));

            var clearIssueField = issueFieldInputs[1];
            Assert.Equal("IFM_areas", clearIssueField.GetProperty("fieldId").GetString());
            Assert.True(clearIssueField.GetProperty("delete").GetBoolean());
            Assert.Contains(
                handler.RequestBodies,
                body => body.Contains("\"fieldId\":\"PVTF_teams\"", StringComparison.Ordinal)
                    && body.Contains("\"text\":\"Project notes\"", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Import_applies_ordinary_multi_select_value_with_target_option_ids()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-project-multi-select-").FullName;
        try
        {
            using var handler = new StubHandler(
                """{"data":{"repository":{"issueOrPullRequest":{"id":"I_target"}}}}""",
                """{"data":{"node":{"projectItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""",
                """{"data":{"addProjectV2ItemById":{"item":{"id":"PVTI_target"}}}}""",
                """{"data":{"updateProjectV2ItemFieldValue":{"projectV2Item":{"id":"PVTI_target"}}}}""",
                """{"data":{"updateProjectV2ItemPosition":{"clientMutationId":"positioned"}}}""");
            using var client = new GitHubGraphQLClient(
                "dummy-token",
                new Uri("https://example.test/graphql"),
                handler,
                delayAsync: null);
            var snapshot = new ProjectSnapshot
            {
                SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
                StatusUpdates = [],
                LinkedRepositories = [],
                LinkedTeams = [],
                Project = new ProjectInfoSnapshot { Title = "Roadmap", Public = false, Closed = false, Template = false },
                Fields =
                [
                    new FieldSnapshot
                    {
                        Name = "Areas",
                        DataType = "MULTI_SELECT",
                        Options =
                        [
                            new SingleSelectOptionSnapshot { Id = "source-platform", Name = "Platform", Color = "PURPLE" },
                            new SingleSelectOptionSnapshot { Id = "source-sdk", Name = "SDK", Color = "GREEN" },
                        ],
                    },
                ],
                Views = [],
                Workflows = [],
                Items =
                [
                    new ItemSnapshot
                    {
                        Type = "ISSUE",
                        Position = 0,
                        IsArchived = false,
                        Repository = "source/repo",
                        Number = 7,
                        FieldValues =
                        [
                            new FieldValueSnapshot
                            {
                                FieldName = "Areas",
                                IsIssueField = false,
                                MultiSelectOptionNames = ["SDK", "Platform"],
                            },
                        ],
                    },
                ],
            };
            var target = new ImportResult
            {
                ProjectId = "PVT_target",
                ProjectNumber = 7,
                Url = "https://github.com/orgs/target/projects/7",
                Outcome = ProjectImportOutcome.Created,
                FieldIds = new Dictionary<string, string> { ["Areas"] = "PVTMSF_areas" },
                OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    ["Areas"] = new Dictionary<string, string>
                    {
                        ["Platform"] = "PVTMSFO_platform",
                        ["SDK"] = "PVTMSFO_sdk",
                    },
                },
                IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            };
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>
                {
                    ["source/repo"] = "target/repo",
                },
            };

            var result = await importer.ImportAsync(
                snapshot,
                target,
                directory,
                TestContext.Current.CancellationToken);

            Assert.Empty(result.Warnings);
            var request = Assert.Single(
                handler.RequestBodies,
                body => body.Contains("updateProjectV2ItemFieldValue", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(request);
            Assert.Contains(
                "value: $value",
                document.RootElement.GetProperty("query").GetString(),
                StringComparison.Ordinal);
            var variables = document.RootElement.GetProperty("variables");
            Assert.Equal("PVT_target", variables.GetProperty("projectId").GetString());
            Assert.Equal("PVTI_target", variables.GetProperty("itemId").GetString());
            Assert.Equal("PVTMSF_areas", variables.GetProperty("fieldId").GetString());
            Assert.Equal(
                ["PVTMSFO_sdk", "PVTMSFO_platform"],
                variables.GetProperty("value").GetProperty("multiSelectOptionIds")
                    .EnumerateArray().Select(id => id.GetString()));
            Assert.DoesNotContain(
                handler.RequestBodies,
                body => body.Contains("setIssueFieldValue", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_round_trips_through_the_file()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-").FullName;
        try
        {
            var log = new ImportLog
            {
                ProjectId = "PVT_abc123",
                SourceSnapshotFingerprint = "snapshot-fingerprint",
            };
            log.Items["0"] = "PVTI_item0";
            log.Items["2"] = "PVTI_item2";
            log.ItemStates["issue:0"] = new ImportItemState
            {
                TargetItemId = "PVTI_item0",
                TargetContentIdentity = "ISSUE:target/repo:1",
            };
            log.ItemStates["issue:2"] = new ImportItemState
            {
                TargetItemId = "PVTI_item2",
                TargetContentIdentity = "ISSUE:target/repo:2",
            };
            log.PendingDrafts["3"] = new PendingDraftOperation
            {
                OperationId = "operation-3",
                AttemptedAt = DateTimeOffset.Parse("2026-07-17T05:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
                Title = "Pending draft",
                Body = "Pending body",
                AssigneeIds = [],
                ExistingItemIds = ["PVTI_existing"],
            };
            log.PendingContents["4"] = new PendingContentOperation
            {
                OperationId = "operation-4",
                AttemptedAt = DateTimeOffset.Parse("2026-07-17T05:01:00Z", System.Globalization.CultureInfo.InvariantCulture),
                ContentId = "I_issue",
                ExistingItemIds = [],
            };
            await log.SaveAsync(directory, cancellationToken);
            await log.SaveAsync(directory, cancellationToken);

            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);

            Assert.NotNull(loaded);
            Assert.Equal(ImportLog.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal("PVT_abc123", loaded.ProjectId);
            Assert.Equal("snapshot-fingerprint", loaded.SourceSnapshotFingerprint);
            Assert.Equal(2, loaded.Items.Count);
            Assert.Equal("PVTI_item0", loaded.Items["0"]);
            Assert.Equal("PVTI_item2", loaded.Items["2"]);
            var pending = Assert.Single(loaded.PendingDrafts);
            Assert.Equal("3", pending.Key);
            Assert.Equal("operation-3", pending.Value.OperationId);
            Assert.Equal(["PVTI_existing"], pending.Value.ExistingItemIds);
            Assert.Equal("I_issue", Assert.Single(loaded.PendingContents).Value.ContentId);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.False(File.Exists(Path.Combine(directory, ImportLog.BackupFileName)));
            Assert.Equal(2, Assert.Single(ResumeStateStore.ReadSnapshots(directory, cancellationToken)).Revision);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Import_rejects_target_switch_when_log_has_pending_operations()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-switch-").FullName;
        try
        {
            var snapshot = new ProjectSnapshot
            {
                SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
                StatusUpdates = [],
                LinkedRepositories = [],
                LinkedTeams = [],
                Project = new ProjectInfoSnapshot
                {
                    Title = "Snapshot",
                    Public = false,
                    Closed = false,
                    Template = false,
                },
                Fields = [],
                Views = [],
                Workflows = [],
                Items = [],
            };
            var log = new ImportLog
            {
                ProjectId = "PVT_original",
                SourceSnapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot),
            };
            log.PendingDrafts["0"] = new PendingDraftOperation
            {
                OperationId = "operation-0",
                AttemptedAt = DateTimeOffset.UtcNow,
                Title = "Pending draft",
                AssigneeIds = [],
                ExistingItemIds = [],
            };
            await log.SaveAsync(directory, cancellationToken);
            using var client = new GitHubGraphQLClient("dummy-token");
            var importer = new ItemImporter(client);
            var target = new ImportResult
            {
                ProjectId = "PVT_different",
                ProjectNumber = 1,
                Url = "https://example.test/project/1",
                Outcome = ProjectImportOutcome.Created,
                FieldIds = new Dictionary<string, string>(),
                OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => importer.ImportAsync(snapshot, target, directory, cancellationToken));

            Assert.Contains("different source snapshot or target project", exception.Message, StringComparison.Ordinal);
            var preserved = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal("PVT_original", preserved!.ProjectId);
            Assert.Single(preserved.PendingDrafts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Import_rejects_changed_snapshot_without_mutating_log_or_target()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-snapshot-").FullName;
        try
        {
            var snapshot = new ProjectSnapshot
            {
                SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
                StatusUpdates = [],
                LinkedRepositories = [],
                LinkedTeams = [],
                Project = new ProjectInfoSnapshot { Title = "Snapshot", Public = false, Closed = false, Template = false },
                Fields = [],
                Views = [],
                Workflows = [],
                Items = [],
            };
            var log = new ImportLog
            {
                ProjectId = "PVT_target",
                SourceSnapshotFingerprint = ImportLog.ComputeSnapshotFingerprint(snapshot),
            };
            await log.SaveAsync(directory, cancellationToken);
            var changed = snapshot with
            {
                Project = snapshot.Project with { ShortDescription = "changed" },
            };
            var target = new ImportResult
            {
                ProjectId = "PVT_target",
                ProjectNumber = 1,
                Url = "https://example.test/project/1",
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string>(),
                OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            };
            using var client = new GitHubGraphQLClient("dummy-token");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => new ItemImporter(client).ImportAsync(changed, target, directory, cancellationToken));

            var preserved = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal(log.SourceSnapshotFingerprint, preserved!.SourceSnapshotFingerprint);
            Assert.Empty(preserved.ItemStates);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Legacy_pending_draft_without_creator_uses_original_exclusions()
    {
        Assert.Equal("new", ItemImporter.SelectReconciledDraftItemId(
            "operation", [("existing", null), ("new", null)], ["existing"], [], expectedCreatorId: null));
    }

    [Fact]
    public void SelectReconciledDraftItemId_returns_only_new_unimported_match()
    {
        var result = ItemImporter.SelectReconciledDraftItemId(
            "operation",
            [("before", null), ("already-imported", null), ("other", "U2"), ("created", "U1")],
            ["before"],
            ["already-imported"],
            "U1");

        Assert.Equal("created", result);
    }

    [Fact]
    public void SelectReconciledDraftItemId_returns_null_when_create_did_not_happen()
    {
        var result = ItemImporter.SelectReconciledDraftItemId(
            "operation",
            [("before", null), ("external", "U2")],
            ["before"],
            [],
            "U1");

        Assert.Null(result);
    }

    [Fact]
    public void SelectReconciledDraftItemId_rejects_multiple_new_matches()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => ItemImporter.SelectReconciledDraftItemId(
                "operation",
                [("created-1", "U1"), ("created-2", "U1")],
                [],
                [],
                "U1"));

        Assert.Contains("multiple new target items", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportLog_load_returns_null_when_missing_and_rejects_corrupt_content()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-").FullName;
        try
        {
            Assert.Null(await ImportLog.LoadAsync(directory, cancellationToken));

            await File.WriteAllTextAsync(Path.Combine(directory, ImportLog.FileName), "{ not json", cancellationToken);
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));

            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                """{"schemaVersion":2,"projectId":"PVT_target","sourceSnapshotFingerprint":"fingerprint","itemStates":{"item":{"targetItemId":null}}}""",
                cancellationToken);
            var malformed = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("malformed item state", malformed.Message, StringComparison.Ordinal);

            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                """{"schemaVersion":2,"projectId":"PVT_target","sourceSnapshotFingerprint":"fingerprint","items":{"0":"PVTI_orphan"},"itemStates":{},"pendingDrafts":{},"pendingContents":{}}""",
                cancellationToken);
            var inconsistent = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("inconsistent item mappings", inconsistent.Message, StringComparison.Ordinal);

            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                """{"schemaVersion":2,"projectId":"PVT_target","sourceSnapshotFingerprint":"fingerprint","items":{"0":"PVTI_item"},"itemStates":{"item":{"targetItemId":"PVTI_item","targetContentIdentity":"DRAFT_ISSUE:assignees:"}},"pendingDrafts":{"0":{"operationId":"op","attemptedAt":"2026-07-17T00:00:00Z","title":"Draft","assigneeIds":[],"existingItemIds":[]}},"pendingContents":{}}""",
                cancellationToken);
            var overlapping = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("overlapping pending item operations", overlapping.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_rejects_legacy_schema_instead_of_ignoring_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-legacy-").FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                """{"projectId":"PVT_old","items":{"0":"PVTI_old"}}""",
                cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));

            Assert.Contains("unsupported schema version 0", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_save_does_not_depend_on_old_backup_path()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-atomic-").FullName;
        try
        {
            var original = new ImportLog
            {
                ProjectId = "PVT_original",
                SourceSnapshotFingerprint = "original",
            };
            await original.SaveAsync(directory, cancellationToken);
            Directory.CreateDirectory(Path.Combine(directory, ImportLog.BackupFileName));

            var replacement = original with { SourceSnapshotFingerprint = "replacement" };
            await replacement.SaveAsync(directory, cancellationToken);

            var preserved = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal("replacement", preserved!.SourceSnapshotFingerprint);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_round_trips_status_update_mappings_and_pending_operations()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-").FullName;
        try
        {
            var log = new ImportLog
            {
                ProjectId = "PVT_status",
                SourceSnapshotFingerprint = "status-fingerprint",
            };
            log.StatusUpdates["0"] = "SU_1";
            log.StatusUpdates["2"] = "SU_3";
            log.PendingStatusUpdates["1"] = new PendingStatusUpdateOperation
            {
                OperationId = "operation-status-1",
                ProjectId = "PVT_status",
            };
            await log.SaveAsync(directory, cancellationToken);

            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);

            Assert.NotNull(loaded);
            Assert.Equal(2, ImportLog.CurrentSchemaVersion);
            Assert.Equal(ImportLog.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal("PVT_status", loaded.ProjectId);
            Assert.Equal(2, loaded.StatusUpdates.Count);
            Assert.Equal("SU_1", loaded.StatusUpdates["0"]);
            Assert.Equal("SU_3", loaded.StatusUpdates["2"]);
            var pending = Assert.Single(loaded.PendingStatusUpdates);
            Assert.Equal("1", pending.Key);
            Assert.Equal("operation-status-1", pending.Value.OperationId);
            Assert.Equal("PVT_status", pending.Value.ProjectId);

            // The item sections stay independent of the status-update sections.
            Assert.Empty(loaded.Items);
            Assert.Empty(loaded.PendingDrafts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_without_status_update_sections_loads_with_empty_maps()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-legacy-").FullName;
        try
        {
            // A schema-2 log written before status updates existed must still resume:
            // CurrentSchemaVersion stays 2, so an older ghpmv's log is still in-contract
            // and its absent statusUpdates/pendingStatusUpdates sections mean "none yet".
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                """{"schemaVersion":2,"projectId":"PVT_target","sourceSnapshotFingerprint":"fingerprint","items":{},"itemStates":{},"pendingDrafts":{},"pendingContents":{}}""",
                cancellationToken);

            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);

            Assert.NotNull(loaded);
            Assert.Empty(loaded.StatusUpdates);
            Assert.Empty(loaded.PendingStatusUpdates);
            Assert.Equal("PVT_target", loaded.ProjectId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Builds a complete schema-2 <c>import-log.json</c> body. Every section is emitted
    /// because <see cref="ImportLog.LoadAsync"/> rejects a log whose collections are
    /// absent, so only the status-update sections under test vary.
    /// </summary>
    private static string StatusUpdateLogJson(string statusUpdates, string pendingStatusUpdates)
        => $$"""
            {"schemaVersion":2,"projectId":"PVT_target","sourceSnapshotFingerprint":"fingerprint","items":{},"itemStates":{},"pendingDrafts":{},"pendingContents":{},"statusUpdates":{{statusUpdates}},"pendingStatusUpdates":{{pendingStatusUpdates}}}
            """;

    [Fact]
    public async Task ImportLog_rejects_duplicate_status_update_target_ids()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-dup-").FullName;
        try
        {
            // Two snapshot indices pointing at one target update means an import created
            // fewer updates than the log claims: resuming would silently skip work.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson("""{"0":"SU_same","1":"SU_same"}""", "{}"),
                cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));

            Assert.Equal(
                "import-log.json contains inconsistent status update mappings and cannot be resumed safely.",
                exception.Message);

            // The identical log with distinct target ids loads, isolating the duplicate.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson("""{"0":"SU_one","1":"SU_two"}""", "{}"),
                cancellationToken);
            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal(2, loaded!.StatusUpdates.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_rejects_keys_present_in_both_status_update_maps()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-overlap-").FullName;
        try
        {
            // Index 0 cannot be both completed and pending.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson(
                    """{"0":"SU_done"}""",
                    """{"0":{"operationId":"op-0","projectId":"PVT_target","existingStatusUpdateIds":[]}}"""),
                cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));

            Assert.Equal(
                "import-log.json contains inconsistent status update mappings and cannot be resumed safely.",
                exception.Message);

            // Distinct keys for the same two records are a legitimate resume state.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson(
                    """{"0":"SU_done"}""",
                    """{"1":{"operationId":"op-0","projectId":"PVT_target","existingStatusUpdateIds":[]}}"""),
                cancellationToken);
            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal("SU_done", Assert.Single(loaded!.StatusUpdates).Value);
            Assert.Equal("1", Assert.Single(loaded.PendingStatusUpdates).Key);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_rejects_non_integer_or_negative_status_update_keys()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-key-").FullName;
        try
        {
            var path = Path.Combine(directory, ImportLog.FileName);

            // Keys are snapshot sequence indices, so they must parse as non-negative ints.
            await File.WriteAllTextAsync(
                path,
                StatusUpdateLogJson("""{"a":"SU_1"}""", "{}"),
                cancellationToken);
            var nonInteger = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("malformed item state", nonInteger.Message, StringComparison.Ordinal);

            await File.WriteAllTextAsync(
                path,
                StatusUpdateLogJson("""{"-1":"SU_1"}""", "{}"),
                cancellationToken);
            var negative = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("malformed item state", negative.Message, StringComparison.Ordinal);

            await File.WriteAllTextAsync(
                path,
                StatusUpdateLogJson(
                    "{}",
                    """{"x":{"operationId":"op","projectId":"PVT_target","existingStatusUpdateIds":[]}}"""),
                cancellationToken);
            var pendingKey = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));
            Assert.Contains("malformed item state", pendingKey.Message, StringComparison.Ordinal);

            // The same log with a well-formed non-negative key loads, proving the key is
            // the only thing the payloads above got wrong.
            await File.WriteAllTextAsync(
                path,
                StatusUpdateLogJson("""{"0":"SU_1"}""", "{}"),
                cancellationToken);
            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal("SU_1", Assert.Single(loaded!.StatusUpdates).Value);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_rejects_blank_status_update_target_ids()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-blank-").FullName;
        try
        {
            // A blank node id cannot be reconciled against the target history.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson("""{"0":"  "}""", "{}"),
                cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => ImportLog.LoadAsync(directory, cancellationToken));

            Assert.Contains("malformed item state", exception.Message, StringComparison.Ordinal);

            // The same log with a real node id loads, isolating the blank value.
            await File.WriteAllTextAsync(
                Path.Combine(directory, ImportLog.FileName),
                StatusUpdateLogJson("""{"0":"SU_real"}""", "{}"),
                cancellationToken);
            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.Equal("SU_real", Assert.Single(loaded!.StatusUpdates).Value);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportLog_rejects_pending_status_update_with_missing_operation_or_project_id()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-importlog-status-pending-").FullName;
        try
        {
            var path = Path.Combine(directory, ImportLog.FileName);

            // Both fields identify the operation that must be reconciled manually.
            var invalidPayloads = new[]
            {
                """{"operationId":"  ","projectId":"PVT_target"}""",
                """{"operationId":"op-0","projectId":""}""",
            };

            foreach (var payload in invalidPayloads)
            {
                await File.WriteAllTextAsync(
                    path,
                    StatusUpdateLogJson("{}", """{"0":""" + payload + "}"),
                    cancellationToken);

                var exception = await Assert.ThrowsAsync<InvalidDataException>(
                    () => ImportLog.LoadAsync(directory, cancellationToken));
                Assert.Contains("malformed item state", exception.Message, StringComparison.Ordinal);
            }

            // The same shape with every field populated loads successfully.
            await File.WriteAllTextAsync(
                path,
                StatusUpdateLogJson(
                    "{}",
                    """{"0":{"operationId":"op-0","projectId":"PVT_target","existingStatusUpdateIds":["legacy-baseline-is-ignored"]}}"""),
                cancellationToken);
            var loaded = await ImportLog.LoadAsync(directory, cancellationToken);
            var pending = Assert.Single(loaded!.PendingStatusUpdates).Value;
            Assert.Equal("op-0", pending.OperationId);
            Assert.Equal("PVT_target", pending.ProjectId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StubHandler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);

        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json"),
            };
        }
    }
}

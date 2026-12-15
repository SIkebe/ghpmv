using System.Net;
using System.Text;
using System.Text.Json;
using Ghpmv.Core.GitHub;
using Ghpmv.Core.Import;
using Ghpmv.Core.Snapshot;

namespace Ghpmv.Core.Tests;

public class ItemImporterResumeTests
{
    [Fact]
    public async Task Field_replay_and_archive_cleanup_failures_keep_distinct_persisted_context()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.CurrentDirectory, "archive-identity-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var handler = new StageResumeHandler("field", failureAttempt: 2, failArchiveRestore: true);
            using var client = new GitHubGraphQLClient("synthetic-token", null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var target = Target with { FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" } };
            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string> { ["source/repo"] = "target/repo" },
                ReapplyCompletedFieldValues = true,
            };
            var failure = await Assert.ThrowsAsync<AggregateException>(
                () => importer.ImportAsync(snapshot, target, directory, cancellationToken));
            Assert.Equal("Text", MigrationDiagnostics.Get(failure)?.Element?.Name);
            var state = Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value;
            Assert.Equal("Field", state.FieldValuesErrorContext?.Element?.Kind);
            Assert.Equal("updateProjectV2ItemFieldValue", state.FieldValuesErrorContext?.Operation);
            Assert.Equal("restoring-item-archive", state.ArchiveErrorContext?.Stage);
            Assert.Equal("archiveProjectV2Item", state.ArchiveErrorContext?.Operation);
            Assert.Equal("PVTI_new", state.ArchiveErrorContext?.Item?.TargetId);
            Assert.Equal(1, state.ArchiveErrorContext?.Item?.Number);
            Assert.DoesNotContain("SYNTHETIC-STAGE-SECRET", state.FieldValuesError + state.ArchiveError, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Second_item_field_failure_persists_its_own_identity_without_values_or_response_body()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.CurrentDirectory, "item-identity-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var handler = new StageResumeHandler("field", failureAttempt: 2);
            using var client = new GitHubGraphQLClient("SYNTHETIC-TOKEN-SECRET", null, handler, (_, _) => Task.CompletedTask);
            var original = CreateStageSnapshot(archived: false, withField: true);
            var item = original.Items[0] with { FieldValues = [new() { FieldName = "Text", Text = "SYNTHETIC-VALUE-SECRET" }] };
            var snapshot = original with
            {
                Source = new() { Owner = "source-org", Number = 12, Title = "Demo project" },
                Items = [item, item with { Number = 2, Position = 1 }],
            };
            var target = Target with { FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" } };
            var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken));
            var context = Assert.IsType<MigrationDiagnosticContext>(MigrationDiagnostics.Get(exception));
            Assert.Equal(2, context.Item?.Number);
            Assert.Equal("source/repo", context.Item?.Repository);
            Assert.Equal("target/repo", context.Item?.TargetRepository);
            Assert.Equal("PVTI_second", context.Item?.TargetId);
            Assert.Equal("Field", context.Element?.Kind);
            Assert.Equal("Text", context.Element?.Name);
            Assert.Equal("PVTF_text", context.Element?.TargetId);
            Assert.Equal("updateProjectV2ItemFieldValue", context.Operation);
            var log = (await ImportLog.LoadAsync(directory, cancellationToken))!;
            var failed = Assert.Single(log.ItemStates.Values, state => state.FieldValuesError is not null);
            Assert.Equal(context, failed.FieldValuesErrorContext);
            var json = Assert.Single(ResumeStateStore.ReadSnapshots(directory, cancellationToken)).Json;
            foreach (var secret in new[] { "SYNTHETIC-STAGE-SECRET", "SYNTHETIC-VALUE-SECRET", "SYNTHETIC-TOKEN-SECRET" })
            {
                Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
            }
            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            Assert.All((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates.Values,
                state => Assert.Null(state.FieldValuesErrorContext));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ambiguous_item_create_is_reconciled_without_resending(bool draft)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft, directory);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = CreateImporter(client);
            var snapshot = CreateSnapshot(draft, assignedDraft: false);

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(snapshot, Target, directory, cancellationToken));

            var pending = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.NotNull(pending);
            if (draft)
            {
                var record = Assert.Single(pending.PendingDrafts).Value;
                Assert.Equal("U_sender", record.CreatorId);
                Assert.Equal(["PVTI_before"], record.ExistingItemIds);
            }
            var operationId = draft
                ? Assert.Single(pending.PendingDrafts).Value.OperationId
                : Assert.Single(pending.PendingContents).Value.OperationId;
            Assert.True(handler.PendingWasPresentAtMutation);
            Assert.Equal(operationId, handler.ClientMutationId);

            handler.Resume = true;
            var result = await importer.ImportAsync(snapshot, Target, directory, cancellationToken);

            var completed = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.NotNull(completed);
            Assert.Equal("PVTI_new", completed.Items["0"]);
            Assert.Empty(completed.PendingDrafts);
            Assert.Empty(completed.PendingContents);
            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(0, result.Created);
            Assert.Equal(1, result.Resumed);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Unknown_draft_creator_preserves_pending_without_resending()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft: true, directory) { HideCreator = true };
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateSnapshot(draft: true, assignedDraft: false);
            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => CreateImporter(client).ImportAsync(snapshot, Target, directory, token));
            handler.Resume = true;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CreateImporter(client).ImportAsync(snapshot, Target, directory, token));
            Assert.Contains("Cannot verify the creator", error.Message, StringComparison.Ordinal);
            var log = await ImportLog.LoadAsync(directory, token);
            Assert.Equal("U_sender", Assert.Single(log!.PendingDrafts).Value.CreatorId);
            Assert.Empty(log.Items);
            Assert.Equal(1, handler.CreateMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Definitive_or_presend_failure_clears_pending_operation(bool failBeforeMutation)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft: true, directory)
            {
                FailBeforeMutation = failBeforeMutation,
                FailDefinitively = !failBeforeMutation,
            };
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = CreateImporter(client);

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => importer.ImportAsync(
                    CreateSnapshot(draft: true, assignedDraft: failBeforeMutation),
                    Target,
                    directory,
                    cancellationToken));

            var log = await ImportLog.LoadAsync(directory, cancellationToken);
            if (failBeforeMutation)
            {
                Assert.Null(log);
            }
            else
            {
                Assert.NotNull(log);
                Assert.Empty(log.PendingDrafts);
                Assert.Empty(log.PendingContents);
            }
            Assert.Equal(failBeforeMutation ? 0 : 1, handler.CreateMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resume_rejects_pending_operation_for_different_item_kind()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft: true, directory);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = CreateImporter(client);

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(CreateSnapshot(draft: true, assignedDraft: false), Target, directory, cancellationToken));
            var mutationCount = handler.CreateMutationCount;

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => importer.ImportAsync(CreateSnapshot(draft: false, assignedDraft: false), Target, directory, cancellationToken));

            var log = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.NotNull(log);
            Assert.Single(log.PendingDrafts);
            Assert.Empty(log.PendingContents);
            Assert.Equal(mutationCount, handler.CreateMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resume_rejects_changed_draft_assignee_identity()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft: true, directory);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var importer = CreateImporter(client);
            var snapshot = CreateSnapshot(draft: true, assignedDraft: false);

            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => importer.ImportAsync(snapshot, Target, directory, cancellationToken));
            var log = await ImportLog.LoadAsync(directory, cancellationToken);
            var pending = Assert.Single(log!.PendingDrafts);
            log.PendingDrafts[pending.Key] = pending.Value with { AssigneeIds = ["changed-id"] };
            await log.SaveAsync(directory, cancellationToken);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => importer.ImportAsync(snapshot, Target, directory, cancellationToken));

            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.PendingDrafts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resume_rejects_removed_repository_mapping_instead_of_skipping()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-resume-").FullName;
        try
        {
            using var handler = new ResumeHandler(draft: false, directory);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => CreateImporter(client).ImportAsync(
                    CreateSnapshot(draft: false, assignedDraft: false),
                    Target,
                    directory,
                    cancellationToken));

            var importerWithoutMapping = new ItemImporter(client);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => importerWithoutMapping.ImportAsync(
                    CreateSnapshot(draft: false, assignedDraft: false),
                    Target,
                    directory,
                    cancellationToken));

            Assert.Contains("repository mapping", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.PendingContents);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("field", false)]
    [InlineData("position", false)]
    [InlineData("archive", false)]
    [InlineData("field", true)]
    [InlineData("position", true)]
    [InlineData("archive", true)]
    public async Task Failed_stage_resumes_without_recreating_item(string failedStage, bool sensitiveDiagnostics)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-stage-resume-").FullName;
        try
        {
            const string sentinel = "SYNTHETIC-STAGE-SECRET";
            var progress = new List<string>();
            using var sink = new SensitiveApiDiagnostics(directory, progress.Add);
            using var handler = new StageResumeHandler(failedStage);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask)
            {
                SensitiveDiagnostics = sensitiveDiagnostics ? sink : null,
            };
            var importer = CreateImporter(client);
            importer.OnProgress = progress.Add;
            var snapshot = CreateStageSnapshot(archived: failedStage == "archive", withField: failedStage == "field");
            var target = Target with
            {
                FieldIds = failedStage == "field"
                    ? new Dictionary<string, string> { ["Text"] = "PVTF_text" }
                    : new Dictionary<string, string>(),
            };

            if (failedStage == "archive")
            {
                var first = await importer.ImportAsync(snapshot, target, directory, cancellationToken);
                Assert.Single(first.Warnings);
                Assert.DoesNotContain(sentinel, string.Join('\n', first.Warnings), StringComparison.Ordinal);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
                    () => importer.ImportAsync(snapshot, target, directory, cancellationToken));
                Assert.DoesNotContain(sentinel, exception.ToString(), StringComparison.Ordinal);
            }

            var interrupted = await ImportLog.LoadAsync(directory, cancellationToken);
            var interruptedState = Assert.Single(interrupted!.ItemStates).Value;
            Assert.Equal("PVTI_new", interruptedState.TargetItemId);
            Assert.NotNull(interruptedState.LastError);
            Assert.DoesNotContain(sentinel, interruptedState.LastError, StringComparison.Ordinal);
            Assert.Contains("FORBIDDEN", interruptedState.LastError, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, Assert.Single(ResumeStateStore.ReadSnapshots(directory, cancellationToken)).Json, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, string.Join('\n', progress), StringComparison.Ordinal);

            var resumedResult = await importer.ImportAsync(snapshot, target, directory, cancellationToken);

            var completed = await ImportLog.LoadAsync(directory, cancellationToken);
            var completedState = Assert.Single(completed!.ItemStates).Value;
            Assert.True(completedState.FieldValuesApplied);
            Assert.True(completedState.PositionApplied);
            Assert.True(completedState.ArchiveApplied);
            Assert.Null(completedState.LastError);
            Assert.False(completed.HasIncompleteItems);
            Assert.Equal(0, resumedResult.Created);
            Assert.Equal(1, resumedResult.Resumed);
            Assert.Equal(0, resumedResult.AlreadyComplete);
            Assert.Equal(0, resumedResult.Skipped);
            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(2, failedStage switch
            {
                "field" => handler.FieldMutationCount,
                "position" => handler.PositionMutationCount,
                _ => handler.ArchiveMutationCount,
            });

            var completeResult = await importer.ImportAsync(snapshot, target, directory, cancellationToken);
            Assert.Equal(0, completeResult.Created);
            Assert.Equal(0, completeResult.Resumed);
            Assert.Equal(1, completeResult.AlreadyComplete);
            Assert.Equal(0, completeResult.Skipped);
            sink.Dispose();
            Assert.Equal(sensitiveDiagnostics, File.Exists(sink.FilePath));
            if (sensitiveDiagnostics)
            {
                Assert.Contains(sentinel, await File.ReadAllTextAsync(sink.FilePath, cancellationToken), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_project_update_reapplies_completed_field_values_without_recreating_item()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-update-reapply-").FullName;
        try
        {
            using var handler = new StageResumeHandler(failedStage: "");
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var target = Target with
            {
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };

            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            var result = await new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "target/repo",
                },
                ReapplyCompletedFieldValues = true,
            }.ImportAsync(snapshot, target, directory, cancellationToken);

            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(2, handler.FieldMutationCount);
            Assert.Equal(1, handler.UnarchiveMutationCount);
            Assert.Equal(2, handler.ArchiveMutationCount);
            Assert.Equal(0, result.Created);
            Assert.Equal(1, result.Resumed);
            Assert.Equal(0, result.AlreadyComplete);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_project_update_unarchives_live_item_when_archive_log_was_not_persisted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-update-archive-recovery-").FullName;
        try
        {
            using var handler = new StageResumeHandler(
                failedStage: "",
                rejectFieldMutationWhenArchived: true);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var target = Target with
            {
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };

            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            var interrupted = await ImportLog.LoadAsync(directory, cancellationToken);
            var interruptedState = Assert.Single(interrupted!.ItemStates).Value;
            interruptedState.ArchiveApplied = false;
            await interrupted.SaveAsync(directory, cancellationToken);

            var result = await new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "target/repo",
                },
                ReapplyCompletedFieldValues = true,
            }.ImportAsync(snapshot, target, directory, cancellationToken);

            Assert.Empty(result.Warnings);
            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(2, handler.FieldMutationCount);
            Assert.Equal(1, handler.UnarchiveMutationCount);
            Assert.Equal(2, handler.ArchiveMutationCount);
            var completedState = Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value;
            Assert.True(completedState.FieldValuesApplied);
            Assert.True(completedState.ArchiveApplied);
            Assert.Null(completedState.LastError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_project_update_rearchives_item_when_field_replay_is_incomplete()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-update-archive-warning-").FullName;
        try
        {
            using var handler = new StageResumeHandler(failedStage: "");
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var targetWithField = Target with
            {
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };

            await CreateImporter(client).ImportAsync(snapshot, targetWithField, directory, cancellationToken);
            var result = await new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "target/repo",
                },
                ReapplyCompletedFieldValues = true,
            }.ImportAsync(
                snapshot,
                targetWithField with { FieldIds = new Dictionary<string, string>() },
                directory,
                cancellationToken);

            Assert.Single(result.Warnings);
            Assert.Equal(1, handler.FieldMutationCount);
            Assert.Equal(1, handler.UnarchiveMutationCount);
            Assert.Equal(2, handler.ArchiveMutationCount);
            var state = Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value;
            Assert.False(state.FieldValuesApplied);
            Assert.True(state.ArchiveApplied);
            Assert.NotNull(state.FieldValuesError);
            Assert.Null(state.ArchiveError);
            var failure = Assert.Single(state.FieldValueFailures!);
            Assert.Equal("Text", failure.Element?.Name);
            Assert.Equal(1, failure.Item?.Number);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_project_update_rearchives_item_when_field_replay_throws()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-update-archive-error-").FullName;
        try
        {
            using var handler = new StageResumeHandler("field", failureAttempt: 2);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var target = Target with
            {
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };

            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "target/repo",
                },
                ReapplyCompletedFieldValues = true,
            };

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => importer.ImportAsync(snapshot, target, directory, cancellationToken));

            Assert.Equal(2, handler.FieldMutationCount);
            Assert.Equal(1, handler.UnarchiveMutationCount);
            Assert.Equal(2, handler.ArchiveMutationCount);
            var state = Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value;
            Assert.False(state.FieldValuesApplied);
            Assert.True(state.ArchiveApplied);
            Assert.NotNull(state.FieldValuesError);
            Assert.Null(state.ArchiveError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_project_update_rearchives_item_when_unarchive_result_is_uncertain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-update-unarchive-error-").FullName;
        try
        {
            using var handler = new StageResumeHandler(
                failedStage: "",
                failUnarchiveAfterApplying: true);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);
            var target = Target with
            {
                Outcome = ProjectImportOutcome.Updated,
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };

            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);
            var importer = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "target/repo",
                },
                ReapplyCompletedFieldValues = true,
            };

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => importer.ImportAsync(snapshot, target, directory, cancellationToken));

            Assert.Equal(1, handler.UnarchiveMutationCount);
            Assert.Equal(2, handler.ArchiveMutationCount);
            var state = Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value;
            Assert.False(state.FieldValuesApplied);
            Assert.True(state.ArchiveApplied);
            Assert.NotNull(state.FieldValuesError);
            Assert.Null(state.ArchiveError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Missing_field_mapping_remains_resumable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-field-resume-").FullName;
        try
        {
            using var handler = new StageResumeHandler(failedStage: "");
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: true, withField: true);

            var first = await CreateImporter(client).ImportAsync(snapshot, Target, directory, cancellationToken);
            Assert.Single(first.Warnings);
            var incomplete = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.True(incomplete!.HasIncompleteItems);
            Assert.NotNull(Assert.Single(incomplete.ItemStates).Value.FieldValuesError);
            Assert.Equal(0, handler.ArchiveMutationCount);

            var targetWithField = Target with
            {
                FieldIds = new Dictionary<string, string> { ["Text"] = "PVTF_text" },
            };
            var resumed = await CreateImporter(client).ImportAsync(snapshot, targetWithField, directory, cancellationToken);

            Assert.True(Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value.FieldValuesApplied);
            Assert.Equal(1, resumed.Resumed);
            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(1, handler.FieldMutationCount);
            Assert.Equal(1, handler.ArchiveMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Partial_field_failure_replays_all_fields_without_recreating_item()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-field-partial-").FullName;
        try
        {
            using var handler = new StageResumeHandler("field", failureAttempt: 2);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var original = CreateStageSnapshot(archived: false, withField: false);
            var snapshot = original with
            {
                Items =
                [
                    original.Items[0] with
                    {
                        FieldValues =
                        [
                            new FieldValueSnapshot { FieldName = "First", Text = "one" },
                            new FieldValueSnapshot { FieldName = "Second", Text = "two" },
                        ],
                    },
                ],
            };
            var target = Target with
            {
                FieldIds = new Dictionary<string, string>
                {
                    ["First"] = "PVTF_first",
                    ["Second"] = "PVTF_second",
                },
            };

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken));
            await CreateImporter(client).ImportAsync(snapshot, target, directory, cancellationToken);

            Assert.Equal(1, handler.CreateMutationCount);
            Assert.Equal(4, handler.FieldMutationCount);
            Assert.True(Assert.Single((await ImportLog.LoadAsync(directory, cancellationToken))!.ItemStates).Value.FieldValuesApplied);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Archive_error_reconciles_already_archived_target()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-archive-reconcile-").FullName;
        try
        {
            using var handler = new StageResumeHandler("archive", archivedAfterFailure: true);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);

            var result = await CreateImporter(client).ImportAsync(
                CreateStageSnapshot(archived: true, withField: false),
                Target,
                directory,
                cancellationToken);

            Assert.Empty(result.Warnings);
            Assert.Equal(1, handler.ArchiveMutationCount);
            var log = await ImportLog.LoadAsync(directory, cancellationToken);
            Assert.True(Assert.Single(log!.ItemStates).Value.ArchiveApplied);
            Assert.False(log.HasIncompleteItems);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Position_resume_reconstructs_after_id_from_completed_predecessor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-position-chain-").FullName;
        try
        {
            using var handler = new StageResumeHandler("position", failureAttempt: 2);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var first = CreateStageSnapshot(archived: false, withField: false).Items[0];
            var snapshot = CreateStageSnapshot(archived: false, withField: false) with
            {
                Items =
                [
                    first,
                    first with { Position = 1, Number = 2 },
                ],
            };

            await Assert.ThrowsAsync<GitHubGraphQLException>(
                () => CreateImporter(client).ImportAsync(snapshot, Target, directory, cancellationToken));
            await CreateImporter(client).ImportAsync(snapshot, Target, directory, cancellationToken);

            Assert.Equal([null, "PVTI_new", "PVTI_new"], handler.PositionAfterIds);
            Assert.Equal(2, handler.CreateMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Reconciled_archive_persists_completion_even_when_cancelled_after_confirmation()
    {
        var directory = Directory.CreateTempSubdirectory("ghpmv-archive-cancel-").FullName;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            using var handler = new StageResumeHandler("archive", archivedAfterFailure: true,
                afterArchiveConfirmation: cancellation.Cancel);
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var failure = await Record.ExceptionAsync(() => CreateImporter(client).ImportAsync(
                CreateStageSnapshot(archived: true, withField: false), Target, directory, cancellation.Token));
            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(failure is null or OperationCanceledException);
            var log = await ImportLog.LoadAsync(directory, TestContext.Current.CancellationToken);
            var state = Assert.Single(log!.ItemStates).Value;
            Assert.True(state.ArchiveApplied);
            Assert.Null(state.ArchiveError);
            Assert.Equal(1, handler.ArchiveMutationCount);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Resume_rejects_changed_repository_mapping_after_creation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-mapping-resume-").FullName;
        try
        {
            using var handler = new StageResumeHandler(failedStage: "");
            using var client = new GitHubGraphQLClient("token", baseUrl: null, handler, (_, _) => Task.CompletedTask);
            var snapshot = CreateStageSnapshot(archived: false, withField: false);
            await CreateImporter(client).ImportAsync(snapshot, Target, directory, cancellationToken);

            var equivalentImporter = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "TARGET/REPO",
                },
            };
            var equivalentResult = await equivalentImporter.ImportAsync(snapshot, Target, directory, cancellationToken);
            Assert.Equal(1, equivalentResult.AlreadyComplete);

            var changedImporter = new ItemImporter(client)
            {
                RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source/repo"] = "other/repo",
                },
            };
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => changedImporter.ImportAsync(snapshot, Target, directory, cancellationToken));

            Assert.Contains("target content mapping no longer matches", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, MigrationDiagnostics.Get(exception)?.Item?.Number);
            Assert.Equal("source/repo", MigrationDiagnostics.Get(exception)?.Item?.Repository);
            Assert.Equal("import-item", MigrationDiagnostics.Get(exception)?.Operation);
            Assert.Equal(1, handler.CreateMutationCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ItemImporter CreateImporter(GitHubGraphQLClient client) => new(client)
    {
        RepositoryMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["source/repo"] = "target/repo",
        },
        UserMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["missing"] = "missing",
        },
    };

    private static ProjectSnapshot CreateSnapshot(bool draft, bool assignedDraft)
        => new()
        {
            SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
            StatusUpdates = [],
            LinkedRepositories = [],
            LinkedTeams = [],
            Project = new ProjectInfoSnapshot { Title = "Project", Public = false, Closed = false, Template = false },
            Fields = [],
            Views = [],
            Workflows = [],
            Items =
            [
                draft
                    ? new ItemSnapshot
                    {
                        Type = "DRAFT_ISSUE",
                        Position = 0,
                        IsArchived = false,
                        Draft = new DraftIssueSnapshot
                        {
                            Title = "Draft",
                            Body = "Body",
                            Assignees = assignedDraft ? ["missing"] : [],
                        },
                        FieldValues = [],
                    }
                    : new ItemSnapshot
                    {
                        Type = "ISSUE",
                        Position = 0,
                        IsArchived = false,
                        Repository = "source/repo",
                        Number = 1,
                        FieldValues = [],
                    },
            ],
        };

    private static ProjectSnapshot CreateStageSnapshot(bool archived, bool withField)
        => new()
        {
            SchemaVersion = ProjectSnapshot.CurrentSchemaVersion,
            StatusUpdates = [],
            LinkedRepositories = [],
            LinkedTeams = [],
            Project = new ProjectInfoSnapshot { Title = "Project", Public = false, Closed = false, Template = false },
            Fields = [],
            Views = [],
            Workflows = [],
            Items =
            [
                new ItemSnapshot
                {
                    Type = "ISSUE",
                    Position = 0,
                    IsArchived = archived,
                    Repository = "source/repo",
                    Number = 1,
                    FieldValues = withField
                        ? [new FieldValueSnapshot { FieldName = "Text", Text = "value" }]
                        : [],
                },
            ],
        };

    private static readonly ImportResult Target = new()
    {
        ProjectId = "PVT_project",
        ProjectNumber = 1,
        Url = "https://github.com/orgs/target/projects/1",
        Outcome = ProjectImportOutcome.Updated,
        FieldIds = new Dictionary<string, string>(),
        OptionIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
        IterationIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
    };

    private sealed class ResumeHandler(bool draft, string logDirectory) : HttpMessageHandler
    {
        public bool Resume { get; set; }

        public bool HideCreator { get; init; }

        public bool FailBeforeMutation { get; init; }

        public bool FailDefinitively { get; init; }

        public bool PendingWasPresentAtMutation { get; private set; }

        public string? ClientMutationId { get; private set; }

        public int CreateMutationCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var query = document.RootElement.GetProperty("query").GetString() ?? string.Empty;

            if (query.Contains("viewer { id }", StringComparison.Ordinal))
            {
                Assert.False(Resume);
                return Json("""{"data":{"viewer":{"id":"U_sender"}}}""");
            }

            if (query.Contains("issueOrPullRequest", StringComparison.Ordinal))
            {
                return Json("""{"data":{"repository":{"issueOrPullRequest":{"id":"I_content"}}}}""");
            }

            if (query.Contains("user(login:", StringComparison.Ordinal))
            {
                return FailBeforeMutation
                    ? Json("""{"data":null,"errors":[{"type":"FORBIDDEN","message":"Lookup failed"}]}""")
                    : Json("""{"data":null,"errors":[{"type":"NOT_FOUND","message":"User not found"}]}""");
            }

            if (query.Contains("projectItems(first: 100", StringComparison.Ordinal))
            {
                Assert.False(draft);
                Assert.Contains("includeArchived: true", query, StringComparison.Ordinal);
                return Resume
                    ? Json("""{"data":{"node":{"projectItems":{"nodes":[{"id":"PVTI_new","project":{"id":"PVT_project"}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""")
                    : Json("""{"data":{"node":{"projectItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
            }

            if (query.Contains("items(first: 100", StringComparison.Ordinal))
            {
                if (!Resume)
                {
                    if (draft)
                    {
                        return Json("""{"data":{"node":{"items":{"nodes":[{"id":"PVTI_before","type":"DRAFT_ISSUE"}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
                    }
                    return Json("""{"data":{"node":{"items":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
                }

                if (!draft)
                {
                    return Json("""{"data":{"node":{"items":{"nodes":[{"id":"PVTI_new","content":{"id":"I_content"}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
                }

                Assert.Contains("creator { ... on Node { id } }", query, StringComparison.Ordinal);
                return Json("""
                    {"data":{"node":{"items":{"nodes":[
                      {"id":"PVTI_before","type":"DRAFT_ISSUE","content":{"title":"Draft","body":"Body","creator":{"id":"U_sender"}}},
                      {"id":"PVTI_external","type":"DRAFT_ISSUE","content":{"title":"Draft","body":"Body","creator":{"id":"U_other"}}},
                      {"id":"PVTI_new","type":"DRAFT_ISSUE","content":{"title":"Draft","body":"Body","creator":{"id":"U_sender"}}}
                    ],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}
                    """.Replace("U_sender", HideCreator ? "" : "U_sender", StringComparison.Ordinal));
            }

            if (query.Contains("addProjectV2DraftIssue", StringComparison.Ordinal)
                || query.Contains("addProjectV2ItemById", StringComparison.Ordinal))
            {
                CreateMutationCount++;
                var pending = await ImportLog.LoadAsync(logDirectory, cancellationToken);
                PendingWasPresentAtMutation = draft
                    ? pending?.PendingDrafts.Count == 1
                    : pending?.PendingContents.Count == 1;
                ClientMutationId = document.RootElement.GetProperty("variables").GetProperty("clientMutationId").GetString();

                if (FailDefinitively)
                {
                    return Json("""{"data":null,"errors":[{"type":"BAD_USER_INPUT","message":"Invalid input"}]}""");
                }

                throw new HttpRequestException("Response ended prematurely.");
            }

            if (query.Contains("updateProjectV2ItemPosition", StringComparison.Ordinal))
            {
                return Json("""{"data":{"updateProjectV2ItemPosition":{"clientMutationId":"position"}}}""");
            }

            throw new InvalidOperationException($"Unexpected GraphQL operation: {query}");
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }

    private sealed class StageResumeHandler(
        string failedStage,
        int failureAttempt = 1,
        bool archivedAfterFailure = false,
        bool rejectFieldMutationWhenArchived = false,
        bool failUnarchiveAfterApplying = false,
        bool failArchiveRestore = false,
        Action? afterArchiveConfirmation = null) : HttpMessageHandler
    {
        private bool _isArchived = archivedAfterFailure;

        public int CreateMutationCount { get; private set; }

        public int FieldMutationCount { get; private set; }

        public int PositionMutationCount { get; private set; }

        public int ArchiveMutationCount { get; private set; }

        public int UnarchiveMutationCount { get; private set; }

        public List<string?> PositionAfterIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var query = document.RootElement.GetProperty("query").GetString() ?? string.Empty;

            if (query.Contains("issueOrPullRequest", StringComparison.Ordinal))
            {
                return Json("""{"data":{"repository":{"issueOrPullRequest":{"id":"I_content"}}}}""");
            }

            if (query.Contains("projectItems(first: 100", StringComparison.Ordinal))
            {
                return Json("""{"data":{"node":{"projectItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
            }

            if (query.Contains("addProjectV2ItemById", StringComparison.Ordinal))
            {
                CreateMutationCount++;
                return CreateMutationCount == 1
                    ? Json("""{"data":{"addProjectV2ItemById":{"item":{"id":"PVTI_new"}}}}""")
                    : Json("""{"data":{"addProjectV2ItemById":{"item":{"id":"PVTI_second"}}}}""");
            }

            if (query.Contains("updateProjectV2ItemFieldValue", StringComparison.Ordinal))
            {
                FieldMutationCount++;
                if (rejectFieldMutationWhenArchived && _isArchived)
                {
                    return Error();
                }

                return ShouldFail("field", FieldMutationCount)
                    ? Error()
                    : Json("""{"data":{"updateProjectV2ItemFieldValue":{"projectV2Item":{"id":"PVTI_new"}}}}""");
            }

            if (query.Contains("updateProjectV2ItemPosition", StringComparison.Ordinal))
            {
                PositionMutationCount++;
                var afterId = document.RootElement.GetProperty("variables").GetProperty("afterId");
                PositionAfterIds.Add(afterId.ValueKind == JsonValueKind.Null ? null : afterId.GetString());
                return ShouldFail("position", PositionMutationCount)
                    ? Error()
                    : Json("""{"data":{"updateProjectV2ItemPosition":{"clientMutationId":"position"}}}""");
            }

            if (query.Contains("unarchiveProjectV2Item", StringComparison.Ordinal))
            {
                UnarchiveMutationCount++;
                _isArchived = false;
                if (failUnarchiveAfterApplying)
                {
                    return Error();
                }

                return Json("""{"data":{"unarchiveProjectV2Item":{"item":{"id":"PVTI_new"}}}}""");
            }

            if (query.Contains("archiveProjectV2Item", StringComparison.Ordinal))
            {
                ArchiveMutationCount++;
                if (ShouldFail("archive", ArchiveMutationCount) || (failArchiveRestore && ArchiveMutationCount > 1))
                {
                    return Error();
                }

                _isArchived = true;
                return Json("""{"data":{"archiveProjectV2Item":{"item":{"id":"PVTI_new"}}}}""");
            }

            if (query.Contains("... on ProjectV2Item { isArchived }", StringComparison.Ordinal))
            {
                if (_isArchived && afterArchiveConfirmation is not null)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new CallbackContent("""{"data":{"node":{"isArchived":true}}}""", afterArchiveConfirmation),
                    };
                }
                return _isArchived
                    ? Json("""{"data":{"node":{"isArchived":true}}}""")
                    : Json("""{"data":{"node":{"isArchived":false}}}""");
            }

            throw new InvalidOperationException($"Unexpected GraphQL operation: {query}");
        }

        private bool ShouldFail(string stage, int count)
            => string.Equals(failedStage, stage, StringComparison.Ordinal) && count == failureAttempt;

        private static HttpResponseMessage Error()
            => Json("""{"data":null,"errors":[{"type":"FORBIDDEN","message":"Injected stage failure SYNTHETIC-STAGE-SECRET","extensions":{"private":"SYNTHETIC-STAGE-SECRET"}}]}""");

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }

    private sealed class CallbackContent(string body, Action afterRead) : StringContent(body, Encoding.UTF8, "application/json")
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                afterRead();
            }
        }
    }
}

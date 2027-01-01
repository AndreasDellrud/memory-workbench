using JasperFx;
using Marten;
using MemoryWorkbench.Core;
using MemoryWorkbench.Persistence;
using Npgsql;
using Xunit;

namespace MemoryWorkbench.Persistence.Tests;

public sealed class MemoryContinuityRecoveryTests
{
    [PostgreSqlFact]
    public async Task Trusted_verification_assessment_is_atomic_and_idempotent_with_maintenance()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_trusted_verification_{Guid.NewGuid():N}";
        var project = "/synthetic/trusted-verifier-persistence";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var claim = (await repository.SubmitAsync(
                Submission("trusted-claim", project),
                now,
                CancellationToken.None)).Memory;
            var reportSubmission = new AgentMemorySubmission
            {
                SubmissionId = "trusted-report",
                Project = project,
                Text = "The trusted artifact supports the claim.",
                SubmittedBy = "synthetic-agent",
                Kind = AgentMemoryKind.VerificationEvidence,
                Evidence = new MemoryEvidence
                {
                    SourceType = "trusted-synthetic-artifact",
                    SourceId = "artifact-1",
                    Locator = "checks/1"
                },
                RelatedMemoryId = claim.Id,
                VerificationOutcome = VerificationOutcome.Supports
            };
            var report = (await repository.SubmitAsync(reportSubmission, now, CancellationToken.None)).Memory;
            var planner = new MemoryMaintenancePlanner();
            await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-trusted", project, MaintenanceRole.Curator, 10, now),
                planner,
                CancellationToken.None);
            var examination = new TrustedVerificationExamination
            {
                ReportMemoryId = report.Id,
                TargetMemoryId = claim.Id,
                Status = VerificationExaminationStatus.Examined,
                Outcome = VerificationOutcome.Supports,
                VerifierIdentity = "trusted-fixture-verifier",
                Evidence = report.Evidence,
                ArtifactSha256 = new string('b', 64),
                TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(claim.Text),
                VerifierPolicyVersion = "trusted-fixture-policy/v1",
                ExaminedAtUtc = now,
                Explanation = "Authorized synthetic artifact was examined."
            };
            var command = new MemoryMaintenanceCommand(
                "verifier-trusted",
                project,
                MaintenanceRole.Verifier,
                10,
                now);

            var run = await repository.RunMaintenanceAsync(command, planner, [examination], CancellationToken.None);
            var replay = await repository.RunMaintenanceAsync(command, planner, [examination], CancellationToken.None);

            Assert.Equal(run.CompletedAtUtc, replay.CompletedAtUtc);
            Assert.Equal(MemoryVerification.Supported, (await repository.GetAsync(claim.Id, CancellationToken.None))?.Verification);
            var assessment = Assert.Single(await repository.GetVerificationAssessmentsAsync(claim.Id, CancellationToken.None));
            Assert.Equal(examination.VerifierIdentity, assessment.VerifierIdentity);
            Assert.Equal(examination.Evidence.Locator, assessment.Evidence.Locator);
            Assert.Equal(examination.ArtifactSha256, assessment.ArtifactSha256);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Concurrent_support_and_refute_preserve_both_assessments_and_finish_contested()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_trusted_verification_race_{Guid.NewGuid():N}";
        var project = "/synthetic/trusted-verifier-race";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var storeA = OpenStore(connectionString, schemaName);
            await storeA.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            using var storeB = OpenStore(connectionString, schemaName);
            var repositoryA = new AgentMemoryRepository(storeA);
            var repositoryB = new AgentMemoryRepository(storeB);
            var claim = (await repositoryA.SubmitAsync(
                Submission("contested-claim", project),
                now,
                CancellationToken.None)).Memory;
            var support = (await repositoryA.SubmitAsync(
                VerificationSubmission("support-report", project, claim.Id, VerificationOutcome.Supports, "artifact-support"),
                now.AddSeconds(1),
                CancellationToken.None)).Memory;
            var refute = (await repositoryA.SubmitAsync(
                VerificationSubmission("refute-report", project, claim.Id, VerificationOutcome.Refutes, "artifact-refute"),
                now.AddSeconds(2),
                CancellationToken.None)).Memory;
            var planner = new MemoryMaintenancePlanner();
            await repositoryA.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-contested", project, MaintenanceRole.Curator, 10, now.AddMinutes(1)),
                planner,
                CancellationToken.None);
            var supportExamination = Examination(claim, support, VerificationOutcome.Supports, 'c');
            var refuteExamination = Examination(claim, refute, VerificationOutcome.Refutes, 'd');

            var runs = await Task.WhenAll(
                repositoryA.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand("verifier-support", project, MaintenanceRole.Verifier, 10, now.AddMinutes(2)),
                    planner,
                    [supportExamination],
                    CancellationToken.None),
                repositoryB.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand("verifier-refute", project, MaintenanceRole.Verifier, 10, now.AddMinutes(2)),
                    planner,
                    [refuteExamination],
                    CancellationToken.None));

            Assert.Equal(2, runs.Select(run => run.Id).Distinct(StringComparer.Ordinal).Count());
            var finalClaim = await repositoryA.GetAsync(claim.Id, CancellationToken.None);
            Assert.Equal(MemoryLifecycle.Disputed, finalClaim?.Lifecycle);
            Assert.Equal(MemoryVerification.Contested, finalClaim?.Verification);
            var assessments = await repositoryA.GetVerificationAssessmentsAsync(claim.Id, CancellationToken.None);
            Assert.Equal(2, assessments.Count);
            Assert.Equal(
                [VerificationOutcome.Supports, VerificationOutcome.Refutes],
                assessments.Select(assessment => assessment.Outcome).Order().ToArray());
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Concurrent_unavailable_attempts_recompute_the_durable_limit_before_commit()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_unavailable_race_{Guid.NewGuid():N}";
        var project = "/synthetic/unavailable-race";
        var now = DateTimeOffset.UtcNow;

        try
        {
            using var storeA = OpenStore(connectionString, schemaName);
            await storeA.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            using var storeB = OpenStore(connectionString, schemaName);
            var repositoryA = new AgentMemoryRepository(storeA);
            var repositoryB = new AgentMemoryRepository(storeB);
            var claim = (await repositoryA.SubmitAsync(
                Submission("unavailable-claim", project),
                now,
                CancellationToken.None)).Memory;
            var report = (await repositoryA.SubmitAsync(
                VerificationSubmission("unavailable-report", project, claim.Id, VerificationOutcome.Supports, "missing-artifact"),
                now.AddSeconds(1),
                CancellationToken.None)).Memory;
            var planner = new MemoryMaintenancePlanner();
            await repositoryA.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-unavailable", project, MaintenanceRole.Curator, 10, now.AddMinutes(1)),
                planner,
                CancellationToken.None);
            var unavailable = UnavailableExamination(claim, report);
            await repositoryA.RunMaintenanceAsync(
                new MemoryMaintenanceCommand(
                    "verifier-unavailable-1",
                    project,
                    MaintenanceRole.Verifier,
                    10,
                    now.AddMinutes(2),
                    report.Id),
                planner,
                [unavailable],
                CancellationToken.None);
            await repositoryA.RunMaintenanceAsync(
                new MemoryMaintenanceCommand(
                    "verifier-unavailable-2",
                    project,
                    MaintenanceRole.Verifier,
                    10,
                    now.AddMinutes(3),
                    report.Id),
                planner,
                [unavailable],
                CancellationToken.None);

            await Task.WhenAll(
                repositoryA.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand(
                        "verifier-unavailable-race-a",
                        project,
                        MaintenanceRole.Verifier,
                        10,
                        now.AddMinutes(4),
                        report.Id),
                    planner,
                    [unavailable],
                    CancellationToken.None),
                repositoryB.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand(
                        "verifier-unavailable-race-b",
                        project,
                        MaintenanceRole.Verifier,
                        10,
                        now.AddMinutes(4),
                        report.Id),
                    planner,
                    [unavailable],
                    CancellationToken.None));

            var assessments = await repositoryA.GetVerificationAssessmentsAsync(report.Id, CancellationToken.None);
            Assert.Equal(
                TrustedVerificationPolicy.MaximumUnavailableAttemptsPerReport,
                assessments.Count(assessment => assessment.Status == VerificationExaminationStatus.Unavailable));
            Assert.Single(assessments, assessment => assessment.Status == VerificationExaminationStatus.Rejected);
            Assert.Equal(
                MemoryVerification.NotApplicable,
                (await repositoryA.GetAsync(report.Id, CancellationToken.None))?.Verification);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Overlapping_project_maintenance_retries_optimistic_conflicts_and_completes_both_runs()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_memory_maintenance_race_{Guid.NewGuid():N}";
        var project = "/synthetic/maintenance-race";

        try
        {
            using var storeA = OpenStore(connectionString, schemaName);
            await storeA.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            using var storeB = OpenStore(connectionString, schemaName);
            var repositoryA = new AgentMemoryRepository(storeA);
            var repositoryB = new AgentMemoryRepository(storeB);
            await repositoryA.SubmitAsync(Submission("race-a", project), DateTimeOffset.UtcNow, CancellationToken.None);
            await repositoryA.SubmitAsync(Submission("race-b", project), DateTimeOffset.UtcNow, CancellationToken.None);
            var planner = new MemoryMaintenancePlanner();

            var runs = await Task.WhenAll(
                repositoryA.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand("curator-race-a", project, MaintenanceRole.Curator, 10, DateTimeOffset.UtcNow),
                    planner,
                    CancellationToken.None),
                repositoryB.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand("curator-race-b", project, MaintenanceRole.Curator, 10, DateTimeOffset.UtcNow),
                    planner,
                    CancellationToken.None));

            Assert.Equal(2, runs.Select(run => run.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(2, (await repositoryA.GetMaintenanceRunsAsync(project, CancellationToken.None)).Count);
            Assert.All(
                await repositoryA.GetForProjectAsync(project, CancellationToken.None),
                memory => Assert.Equal(MemoryLifecycle.Active, memory.Lifecycle));
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Owner_correction_rejects_a_second_request_from_a_stale_target_view()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_memory_owner_stale_{Guid.NewGuid():N}";
        var project = "/synthetic/owner-correction";

        try
        {
            using var store = OpenStore(connectionString, schemaName);
            await store.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            var repository = new AgentMemoryRepository(store);
            var original = (await repository.SubmitAsync(
                Submission("original", project),
                DateTimeOffset.UtcNow,
                CancellationToken.None)).Memory;
            await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-owner", project, MaintenanceRole.Curator, 10, DateTimeOffset.UtcNow),
                new MemoryMaintenancePlanner(),
                CancellationToken.None);
            var first = await repository.ApplyOwnerCorrectionAsync(
                OwnerCorrection("owner-first", original.Id, project, "Current owner correction."),
                DateTimeOffset.UtcNow,
                CancellationToken.None);

            await Assert.ThrowsAsync<StaleMemoryCorrectionException>(() => repository.ApplyOwnerCorrectionAsync(
                OwnerCorrection("owner-stale", original.Id, project, "Stale competing correction."),
                DateTimeOffset.UtcNow,
                CancellationToken.None));

            Assert.Equal(MemoryLifecycle.Active, (await repository.GetAsync(first.Id, CancellationToken.None))?.Lifecycle);
            Assert.Equal(first.Id, (await repository.GetAsync(original.Id, CancellationToken.None))?.SupersededByMemoryId);
            var replay = (await repository.SubmitAsync(Submission("repackaged", project) with
            {
                Text = original.Text,
                Evidence = original.Evidence with { SourceId = "new-package" }
            }, DateTimeOffset.UtcNow, CancellationToken.None)).Memory;
            await repository.RunMaintenanceAsync(
                new MemoryMaintenanceCommand("curator-repackaged", project, MaintenanceRole.Curator, 10, DateTimeOffset.UtcNow),
                new MemoryMaintenancePlanner(), CancellationToken.None);
            var context = new ProjectContextComposer().Compose(project, [],
                await repository.GetForProjectAsync(project, CancellationToken.None));
            Assert.DoesNotContain(context.Memories, memory => memory.Id == replay.Id);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Concurrent_duplicate_submission_creates_one_logical_memory_and_history_entry()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_memory_race_{Guid.NewGuid():N}";
        var submission = new AgentMemorySubmission
        {
            SubmissionId = "concurrent-retry",
            Project = "/synthetic/concurrent",
            Text = "One logical observation.",
            SubmittedBy = "synthetic-agent",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic-session",
                SourceId = "session-race",
                Locator = "turn/1"
            }
        };

        try
        {
            using var storeA = OpenStore(connectionString, schemaName);
            await storeA.Storage.Database.ApplyAllConfiguredChangesToDatabaseAsync();
            using var storeB = OpenStore(connectionString, schemaName);
            var repositoryA = new AgentMemoryRepository(storeA);
            var repositoryB = new AgentMemoryRepository(storeB);

            var results = await Task.WhenAll(
                repositoryA.SubmitAsync(submission, DateTimeOffset.UtcNow, CancellationToken.None),
                repositoryB.SubmitAsync(submission, DateTimeOffset.UtcNow.AddSeconds(1), CancellationToken.None));

            Assert.Equal(1, results.Count(result => result.Created));
            Assert.Equal(results[0].Memory.Id, results[1].Memory.Id);
            var history = await repositoryA.GetHistoryAsync(results[0].Memory.Id, CancellationToken.None);
            Assert.Single(history);
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    [PostgreSqlFact]
    public async Task Submitted_memory_survives_worker_interruption_and_a_fresh_session_retrieves_it()
    {
        var connectionString = Environment.GetEnvironmentVariable("MEMORY_WORKBENCH_TEST_DATABASE")!;
        var schemaName = $"mwb_memory_test_{Guid.NewGuid():N}";
        var submittedAt = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero);
        var submission = new AgentMemorySubmission
        {
            SubmissionId = "session-a-checkpoint-1",
            Project = "/synthetic/memory-workbench",
            Text = "The scoped retrieval contract test passed at revision synthetic-1.",
            SubmittedBy = "synthetic-working-session",
            Kind = AgentMemoryKind.Observation,
            Evidence = new MemoryEvidence
            {
                SourceType = "synthetic-test-run",
                SourceId = "run-1",
                Locator = "test/scoped-retrieval"
            },
            Uncertainty = "Synthetic fixture; not live customer evidence."
        };

        try
        {
            string memoryId;
            using (var initialStore = OpenStore(connectionString, schemaName))
            {
                var repository = new AgentMemoryRepository(initialStore);
                var submitted = await repository.SubmitAsync(submission, submittedAt, CancellationToken.None);
                Assert.True(submitted.Created);
                Assert.Equal(MemoryLifecycle.Pending, submitted.Memory.Lifecycle);
                memoryId = submitted.Memory.Id;
            }

            // The submitting process ended before maintenance ran. A new worker process
            // resumes from the durable pending record and idempotent run identifiers.
            using (var restartedWorkerStore = OpenStore(connectionString, schemaName))
            {
                var repository = new AgentMemoryRepository(restartedWorkerStore);
                var pending = await repository.GetAsync(memoryId, CancellationToken.None);
                Assert.Equal(MemoryLifecycle.Pending, pending?.Lifecycle);

                var planner = new MemoryMaintenancePlanner();
                var curator = await repository.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand(
                        $"curator-{memoryId}",
                        submission.Project,
                        MaintenanceRole.Curator,
                        10,
                        submittedAt.AddMinutes(1)),
                    planner,
                    CancellationToken.None);
                var curatorReplay = await repository.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand(
                        $"curator-{memoryId}",
                        submission.Project,
                        MaintenanceRole.Curator,
                        10,
                        submittedAt.AddHours(1)),
                    planner,
                    CancellationToken.None);
                var verifier = await repository.RunMaintenanceAsync(
                    new MemoryMaintenanceCommand(
                        $"verifier-{memoryId}",
                        submission.Project,
                        MaintenanceRole.Verifier,
                        10,
                        submittedAt.AddMinutes(2)),
                    planner,
                    CancellationToken.None);

                Assert.Equal(curator.StartedAtUtc, curatorReplay.StartedAtUtc);
                Assert.Equal(1, curator.ExaminedItems);
                Assert.Equal(1, verifier.UnsupportedItems);
            }

            using (var freshSessionStore = OpenStore(connectionString, schemaName))
            {
                var repository = new AgentMemoryRepository(freshSessionStore);
                var retry = await repository.SubmitAsync(
                    submission,
                    submittedAt.AddDays(1),
                    CancellationToken.None);
                var memories = await repository.GetForProjectAsync(submission.Project, CancellationToken.None);
                var context = new ProjectContextComposer().Compose(submission.Project, [], memories);
                var history = await repository.GetHistoryAsync(memoryId, CancellationToken.None);
                var runs = await repository.GetMaintenanceRunsAsync(submission.Project, CancellationToken.None);

                Assert.False(retry.Created);
                Assert.False(context.Abstained);
                var retrieved = Assert.Single(context.Memories);
                Assert.Equal(memoryId, retrieved.Id);
                Assert.Equal(MemoryAuthority.AgentObservation, retrieved.Authority);
                Assert.Equal(MemoryVerification.Unverified, retrieved.Verification);
                Assert.Equal(3, history.Count);
                Assert.Equal(2, runs.Count);
            }
        }
        finally
        {
            await DropSchemaAsync(connectionString, schemaName);
        }
    }

    private static AgentMemorySubmission Submission(string id, string project) => new()
    {
        SubmissionId = id,
        Project = project,
        Text = $"Observation {id}.",
        SubmittedBy = "synthetic-agent",
        Kind = AgentMemoryKind.Observation,
        Evidence = new MemoryEvidence
        {
            SourceType = "synthetic-session",
            SourceId = $"session-{id}",
            Locator = $"turn/{id}"
        }
    };

    private static AgentMemorySubmission VerificationSubmission(
        string id,
        string project,
        string targetId,
        VerificationOutcome outcome,
        string artifactId) => new()
        {
            SubmissionId = id,
            Project = project,
            Text = $"Verification report {id}.",
            SubmittedBy = "synthetic-agent",
            Kind = AgentMemoryKind.VerificationEvidence,
            Evidence = new MemoryEvidence
            {
                SourceType = "trusted-synthetic-artifact",
                SourceId = artifactId,
                Locator = $"checks/{artifactId}"
            },
            RelatedMemoryId = targetId,
            VerificationOutcome = outcome
        };

    private static TrustedVerificationExamination Examination(
        AgentMemoryRecord claim,
        AgentMemoryRecord report,
        VerificationOutcome outcome,
        char artifactHashCharacter) => new()
        {
            ReportMemoryId = report.Id,
            TargetMemoryId = claim.Id,
            Status = VerificationExaminationStatus.Examined,
            Outcome = outcome,
            VerifierIdentity = "trusted-fixture-verifier",
            Evidence = report.Evidence,
            ArtifactSha256 = new string(artifactHashCharacter, 64),
            TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(claim.Text),
            VerifierPolicyVersion = "trusted-fixture-policy/v1",
            ExaminedAtUtc = DateTimeOffset.UtcNow,
            Explanation = "Authorized synthetic artifact was examined."
        };

    private static TrustedVerificationExamination UnavailableExamination(
        AgentMemoryRecord claim,
        AgentMemoryRecord report) => new()
        {
            ReportMemoryId = report.Id,
            TargetMemoryId = claim.Id,
            Status = VerificationExaminationStatus.Unavailable,
            Outcome = null,
            VerifierIdentity = "trusted-fixture-verifier",
            Evidence = report.Evidence,
            ArtifactSha256 = new string('e', 64),
            TargetContentSha256 = TrustedVerificationIdentity.ClaimContentSha256(claim.Text),
            VerifierPolicyVersion = "trusted-fixture-policy/v1",
            ExaminedAtUtc = DateTimeOffset.UtcNow,
            Explanation = "Authorized synthetic artifact was unavailable."
        };

    private static OwnerMemoryCorrection OwnerCorrection(
        string submissionId,
        string targetMemoryId,
        string project,
        string text) => new(
            submissionId,
            targetMemoryId,
            project,
            text,
            "synthetic-owner",
            "Synthetic correction test.",
            new MemoryEvidence
            {
                SourceType = "synthetic-owner-decision",
                SourceId = submissionId,
                Locator = $"decision/{submissionId}"
            });

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    private static IDocumentStore OpenStore(string connectionString, string schemaName) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.DatabaseSchemaName = schemaName;
            options.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            options.Schema.For<AgentMemoryRecord>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryMaintenanceRun>().UseOptimisticConcurrency(true);
            options.Schema.For<MemoryVerificationAssessment>();
        });
}

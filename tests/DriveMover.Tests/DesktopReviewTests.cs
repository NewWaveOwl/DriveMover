using DriveMover.Desktop;
using DriveMover.Domain;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class DesktopReviewTests
{
    [Fact]
    public void InspectionProgressUsesLiveCountsAndOnlyDeterminateTotals()
    {
        var viewModel = new MainViewModel(preview: true);
        var job = viewModel.CurrentJob!;
        var scanning = new MigrationProgress(MigrationPhase.Scanning, 1000, 0, 100, 0);
        void Apply(MigrationProgress progress, JobState state = JobState.Running) =>
            viewModel.ApplySummary(new JobSummary(job.Id, job.Request, state, progress, null, null, 1));
        // A worker from an earlier build does not send inspection fields.
        Apply(scanning);
        Assert.True(viewModel.ProgressIndeterminate);
        Assert.Equal("Scanning…", viewModel.ProgressLabel);
        Apply(scanning with { Inspection = new(MigrationInspectionStage.ListingSource, 12) });
        Assert.True(viewModel.ProgressIndeterminate);
        Assert.Equal("12 entries listed", viewModel.FileCount);

        Apply(scanning with { Inspection = new(MigrationInspectionStage.CheckingEntries, 25, 100) });
        Assert.False(viewModel.ProgressIndeterminate);
        Assert.Equal(25, viewModel.ProgressPercent);
        Assert.Equal("25 / 100 entries", viewModel.FileCount);
        viewModel.SelectMode(!viewModel.EasyMode);
        Assert.Equal(25, viewModel.ProgressPercent);
        Assert.Equal("Checking files and folders…", viewModel.TransferEstimate);

        Apply(scanning with { Phase = MigrationPhase.Paused, Inspection = new(MigrationInspectionStage.ListingSource, 12) }, JobState.Paused);
        Assert.False(viewModel.ProgressIndeterminate);
        Assert.False(job.InspectionActive);
        Apply(new(MigrationPhase.Copying, 1000, 500, 100, 50));
        Assert.Equal(50, viewModel.ProgressPercent);
        Assert.Equal("50 / 100 files", viewModel.FileCount);

        Apply(new(MigrationPhase.Verifying, 1000, 200, 100, 20,
            Inspection: new(MigrationInspectionStage.VerifyingFiles, 75, 100)));
        Assert.Equal(75, viewModel.ProgressPercent);
        Assert.Equal("75 / 100 files", viewModel.FileCount);
        Assert.Equal(20, job.Progress.VerifiedFiles);
    }

    [Fact]
    public void EasySelectionLinesPreserveExactWhitespace()
    {
        var selected = EasyMigrationDialog.ParseSelectionLines(" Reports\r\nReports \n\nParent/ Child \r\n ");
        Assert.Equal([" Reports", "Reports ", "Parent/ Child ", " "], selected);
        Assert.Empty(EasyMigrationDialog.ParseSelectionLines("\r\n\n"));
    }

    [Fact]
    public void EasyIgnoresHiddenProFilterAndProRetainsIt()
    {
        var viewModel = new MainViewModel(preview: true);
        var job = viewModel.CurrentJob!;
        viewModel.SelectMode(false);
        viewModel.Navigate("Active transfers");
        viewModel.QueueFilter = "Failed";
        Assert.Empty(viewModel.DisplayJobs);

        viewModel.SelectMode(true);
        Assert.Contains(job, viewModel.DisplayJobs);
        Assert.Contains(viewModel.DisplayJobs, item => item.Status == "Queued");
        Assert.True(viewModel.HasJobs);

        viewModel.SelectMode(false);
        Assert.Equal("Failed", viewModel.QueueFilter);
        Assert.Empty(viewModel.DisplayJobs);
    }

    [Fact]
    public void EveryWorkerSnapshotUpdatesStatusAndClearsPreviousError()
    {
        var viewModel = new MainViewModel(preview: true);
        var job = viewModel.CurrentJob!;
        var observed = new List<(string Status, string? Error)>();
        job.PropertyChanged += (_, _) => observed.Add((job.Status, job.Error));
        viewModel.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Failed,
            new(MigrationPhase.Failed, 100, 0, 1, 0), null, "Synthetic failure", 1));
        Assert.True(viewModel.HasCurrentError);

        viewModel.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Running,
            new(MigrationPhase.Copying, 100, 50, 1, 0), null, null, 2));
        Assert.Equal("Running", job.Status);
        Assert.False(viewModel.HasCurrentError);
        Assert.Null(job.Error);
        Assert.DoesNotContain(observed, value => value.Status == "Running" && value.Error == "Synthetic failure");

        viewModel.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Running,
            new(MigrationPhase.Retrying, 100, 50, 1, 0), null, "Temporary network issue", 2));
        Assert.Equal("Retrying", job.Status);
        Assert.Equal("Temporary network issue", viewModel.CurrentError);

        viewModel.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Verified,
            new(MigrationPhase.Completed, 100, 100, 1, 1), null, null, 2));
        Assert.Equal("Verified", job.Status);
        Assert.False(viewModel.HasCurrentError);
    }
}

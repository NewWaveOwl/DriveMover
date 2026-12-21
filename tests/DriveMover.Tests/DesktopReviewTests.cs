using DriveMover.Desktop;
using DriveMover.Domain;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class DesktopReviewTests
{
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

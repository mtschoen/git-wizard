using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using GitWizardUI.ViewModels.Services;

namespace GitWizardTests;

/// <summary>
/// The failure and alert paths of the per-row commands (Fork launch, checkout of the matching branch,
/// a failing alert dialog) as the user sees them: an alert and an error-log entry.
/// </summary>
[TestFixture]
[NonParallelizable]
public class RepositoryCommandsViewModelTests
{
    Action<string?>? _originalLogMethod;
    bool _originalSilentMode;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.SilentMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.LogMethod = _originalLogMethod!;
    }

    sealed class ThrowingRefreshClock : TimeProvider
    {
        readonly TaskCompletionSource _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Faulted => _faulted.Task;

        public override long GetTimestamp()
        {
            _faulted.TrySetResult();
            throw new InvalidOperationException("refresh clock exploded");
        }
    }

    sealed class ThrowingSecondPostDispatcher : IUiDispatcher
    {
        readonly StubUiDispatcher _inner = new();
        readonly TaskCompletionSource _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _postCount;

        public bool IsOnUiThread => _inner.IsOnUiThread;
        public Task Faulted => _faulted.Task;

        public void Post(Action action, string callbackName = "")
        {
            if (Interlocked.Increment(ref _postCount) == 2)
            {
                _faulted.TrySetResult();
                throw new InvalidOperationException("checkout dispatcher exploded");
            }

            _inner.Post(action, callbackName);
        }

        public Task InvokeAsync(Action action, string callbackName = "") => _inner.InvokeAsync(action, callbackName);
        public Task InvokeAsync(Func<Task> action, string callbackName = "") => _inner.InvokeAsync(action, callbackName);
    }

    sealed class ThrowingDialogs : IUserDialogs
    {
        public Task ShowAlertAsync(string title, string message)
            => throw new InvalidOperationException("dialog host is gone");

        public Task<bool> ConfirmAsync(string title, string message, string acceptLabel = "Yes", string cancelLabel = "No")
            => throw new InvalidOperationException("dialog host is gone");
    }

    static Task ConfigureForkPathAsync(string forkPath)
    {
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        configuration.ForkPath = forkPath;
        return configuration.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath());
    }

    [Test]
    public async Task OpenInFork_DirectoryMissing_ShowsInvalidPathAlert()
    {
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);
        using var missing = new TempDirectory(create: false);

        await viewModel.Commands.OpenInForkAsync(new RepositoryNodeViewModel(new GitWizardRepository(missing.Path)));

        Assert.That(dialogs.AlertCalls.Single(), Is.EqualTo(new StubUserDialogs.AlertCall("Error", "Invalid repository path")));
    }

    [Test]
    public async Task OpenInFork_ConfiguredForkMissing_NamesTheConfiguredPath()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repositoryDirectory = new TempDirectory();
        var forkPath = Path.Combine(sandbox.Path, "missing", "Fork.exe");
        await ConfigureForkPathAsync(forkPath);
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);

        await viewModel.Commands.OpenInForkAsync(new RepositoryNodeViewModel(new GitWizardRepository(repositoryDirectory.Path)));

        var alert = dialogs.AlertCalls.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alert.Title, Is.EqualTo("Error"));
            Assert.That(alert.Message, Does.Contain(forkPath).And.Contain("Please ensure Fork is installed."));
        }
    }

    [Test]
    public async Task OpenInFork_ForkCannotBeLaunched_AlertsAndLogsTheFailure()
    {
        using var sandbox = new LocalFilesSandbox();
        using var repositoryDirectory = new TempDirectory();
        var notAProgram = Path.Combine(sandbox.Path, "Fork.exe");
        await File.WriteAllTextAsync(notAProgram, "this is not an executable");
        await ConfigureForkPathAsync(notAProgram);
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);

        await viewModel.Commands.OpenInForkAsync(new RepositoryNodeViewModel(new GitWizardRepository(repositoryDirectory.Path)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls.Single().Message, Does.StartWith("Could not launch Fork: "));
            Assert.That(viewModel.ErrorLog.Entries.Single().Message, Does.StartWith("Could not launch Fork: "));
            Assert.That(viewModel.ErrorLog.Entries.Single().RepositoryPath, Is.EqualTo(repositoryDirectory.Path));
        }
    }

    [Test]
    public async Task AlertDialogFailure_IsRecordedInTheErrorLogInsteadOfPropagating()
    {
        await using var viewModel = TestViewModels.Create(dialogs: new ThrowingDialogs());
        using var missing = new TempDirectory(create: false);

        await viewModel.Commands.OpenInForkAsync(new RepositoryNodeViewModel(new GitWizardRepository(missing.Path)));

        Assert.That(viewModel.ErrorLog.Entries.Single().Message,
            Is.EqualTo("Failed to display alert dialog: dialog host is gone"));
    }

    [Test]
    public async Task CheckoutMatchingBranch_Succeeds_RefreshesTheRowWithoutLoggingAnError()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.DetachHead();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var node = new RepositoryNodeViewModel(repository);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.PropertyChanged += (_, _) => updated.TrySetResult();
        await using var viewModel = TestViewModels.Create();

        viewModel.Commands.CheckoutMatchingBranch(node);

        await updated.Task;
        Assert.That(viewModel.ErrorLog.Count, Is.EqualTo(0));
    }

    [Test]
    public async Task DeepRefreshRepository_EscapingWorkerFault_LogsCommandAndException()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var clock = new ThrowingRefreshClock();
        var repository = new GitWizardRepository(fixture.Path) { RefreshClock = clock };
        var node = new RepositoryNodeViewModel(repository);
        var outputs = new ConcurrentQueue<string?>();
        var faultLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GitWizardLog.LogMethod = message =>
        {
            outputs.Enqueue(message);
            if (message?.Contains("refresh clock exploded", StringComparison.Ordinal) == true)
            {
                faultLogged.TrySetResult();
            }
        };
        await using var viewModel = TestViewModels.Create();

        viewModel.Commands.DeepRefreshRepository(node);
        await clock.Faulted;
        await faultLogged.Task;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Status, Is.EqualTo(RefreshStatus.Refreshing));
            Assert.That(outputs, Has.Some.Contains("Deep refresh failed."));
            Assert.That(outputs, Has.Some.Contains("refresh clock exploded"));
        }
    }

    [Test]
    public async Task CheckoutMatchingBranch_EscapingWorkerFault_LogsCommandAndException()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.DetachHead();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var node = new RepositoryNodeViewModel(repository);
        var branchName = node.MatchingBranchName!;
        TempRepoFixture.RunGit(fixture.Path, "branch", "-D", branchName);
        var dispatcher = new ThrowingSecondPostDispatcher();
        var dialogs = new StubUserDialogs();
        var outputs = new ConcurrentQueue<string?>();
        var faultLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GitWizardLog.LogMethod = message =>
        {
            outputs.Enqueue(message);
            if (message?.Contains("checkout dispatcher exploded", StringComparison.Ordinal) == true)
            {
                faultLogged.TrySetResult();
            }
        };
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher, dialogs: dialogs);

        viewModel.Commands.CheckoutMatchingBranch(node);
        await dispatcher.Faulted;
        await faultLogged.Task;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls.Single().Title, Is.EqualTo("Checkout Failed"));
            Assert.That(outputs, Has.Some.Contains("Checkout matching branch failed."));
            Assert.That(outputs, Has.Some.Contains("checkout dispatcher exploded"));
        }
    }

    [Test]
    public async Task CheckoutMatchingBranch_BranchDeletedMeanwhile_AlertsAndLogsTheFailure()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.DetachHead();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var node = new RepositoryNodeViewModel(repository);
        var branchName = node.MatchingBranchName!;
        TempRepoFixture.RunGit(fixture.Path, "branch", "-D", branchName);
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);
        // The stub dispatcher runs the posted alert and then the posted error inline, so the logged error is the
        // last step of the failure path.
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorLog = viewModel.ErrorLog;
        errorLog.PropertyChanged += (_, _) =>
        {
            if (errorLog.Count > 0)
            {
                errorLogged.TrySetResult();
            }
        };

        viewModel.Commands.CheckoutMatchingBranch(node);

        await errorLogged.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls.Single().Title, Is.EqualTo("Checkout Failed"));
            Assert.That(viewModel.ErrorLog.Entries.Single().Message, Does.StartWith($"Could not check out branch '{branchName}': "));
        }
    }

    [Test]
    public async Task RefreshIndexAsync_NullOrGroupHeader_DoesNothing()
    {
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);

        await viewModel.Commands.RefreshIndexAsync(null);
        await viewModel.Commands.RefreshIndexAsync(RepositoryNodeViewModel.CreateGroupHeader("Group"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls, Is.Empty);
            Assert.That(viewModel.ErrorLog.Entries, Is.Empty);
        }
    }
}

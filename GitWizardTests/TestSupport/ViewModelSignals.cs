using System.ComponentModel;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Awaits a scalar state of a <see cref="MainViewModel"/> through the property-change notifications
/// <see cref="LiveWatchViewModel"/> and <see cref="StatusHeaderViewModel"/> already raise.
/// The condition is checked once after subscribing and again on every notification, so a state reached before
/// the call or on another thread is not missed. Tests that wait on repository collection or row state should
/// serialize mutations and reads through <see cref="QueuedUiDispatcher"/> instead of enumerating across threads.
/// A state that never arrives leaves the task pending until the test host ends the run.
/// </summary>
static class ViewModelSignals
{
    public static Task UntilAsync(MainViewModel viewModel, Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(condition);
        return new MainViewModelStateWait(viewModel, condition).Start();
    }

    sealed class MainViewModelStateWait(MainViewModel viewModel, Func<bool> condition)
    {
        readonly Lock _gate = new();
        readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool _detached;

        public Task Start()
        {
            lock (_gate)
            {
                viewModel.LiveWatch.PropertyChanged += OnStateChanged;
                viewModel.StatusHeader.PropertyChanged += OnStateChanged;
            }

            Evaluate();
            return _reached.Task;
        }

        void OnStateChanged(object? sender, PropertyChangedEventArgs arguments) => Evaluate();

        void Evaluate()
        {
            if (_reached.Task.IsCompleted)
            {
                return;
            }

            bool satisfied;
            try
            {
                satisfied = condition();
            }
            catch (Exception exception)
            {
                Detach();
                _reached.TrySetException(exception);
                return;
            }

            if (satisfied)
            {
                Detach();
                _reached.TrySetResult();
            }
        }

        void Detach()
        {
            lock (_gate)
            {
                if (_detached)
                {
                    return;
                }

                _detached = true;
                viewModel.LiveWatch.PropertyChanged -= OnStateChanged;
                viewModel.StatusHeader.PropertyChanged -= OnStateChanged;
            }
        }
    }
}

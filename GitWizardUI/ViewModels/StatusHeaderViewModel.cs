using System.ComponentModel;

namespace GitWizardUI.ViewModels;

public sealed class StatusHeaderViewModel : INotifyPropertyChanged
{
    public string HeaderText
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HeaderText)));
        }
    } = "GitWizard";

    internal string? LastRefreshMessage { get; set; }

    internal bool IsShowingLiveScanWarning { get; private set; }

    internal void ShowRefreshMessage(string message)
    {
        IsShowingLiveScanWarning = false;
        HeaderText = message;
    }

    internal void ShowLiveMessage(string message, bool hasScanErrors = false)
    {
        IsShowingLiveScanWarning = hasScanErrors;
        HeaderText = message;
    }

    internal void ShowFilterInfo(FilterType filter, GroupMode groupMode, int repositoryCount,
        IReadOnlyCollection<RepositoryNodeViewModel> visibleRows)
    {
        IsShowingLiveScanWarning = false;
        if (filter == FilterType.None && groupMode == GroupMode.None)
        {
            HeaderText = LastRefreshMessage ?? $"{repositoryCount} repositories";
        }
        else if (groupMode != GroupMode.None)
        {
            // Repositories can also hold an expanded group header's children as flat rows
            // (ToggleGroupExpand / AddToGroups insert them there for display), so the group
            // count must count headers specifically, not every row (issue #241 addendum: the
            // header read "953 repositories in 2 groups" while six groups were listed).
            var groupCount = visibleRows.Count(row => row.IsGroupHeader);
            HeaderText = $"{repositoryCount} repositories in {groupCount} groups";
        }
        else
        {
            HeaderText = $"Showing {visibleRows.Count} of {repositoryCount} repositories";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

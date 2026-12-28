using System.ComponentModel;
using Asuka.Core;
using Asuka.Protocols;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Asuka.App;

public sealed class GroupManagementDialog : ContentDialog, IDisposable
{
    private readonly AppEnvironment _environment;
    private readonly User _operator;
    private readonly ProtocolCapabilities _capabilities;
    private readonly Chat _chat;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly ListView _rosterList = new() { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 260 };
    private readonly ComboBox _candidateBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _newPersonaName = new() { Header = "New persona name" };
    private readonly Button _createPersona = new() { Content = "Create persona", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _addHint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _groupNameBox = new();
    private readonly ToggleSwitch _wholeMuteSwitch = new();
    private readonly GroupMuteExpiryTimer _muteExpiryTimer;
    private readonly ToggleSwitch _anonymousSwitch = new();
    private readonly TextBox _cardBox = new() { PlaceholderText = "Selected member card" };
    private readonly TextBox _titleBox = new() { PlaceholderText = "Selected member title" };
    private readonly InfoBar _status = new() { IsClosable = true };
    private readonly TextBlock _actingAs = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _renameButton = new() { Content = "Rename", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _applyIdentityButton = new() { Content = "Apply profile", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _toggleAdminButton = new() { Content = "Make admin" };
    private readonly Button _muteButton = new() { Content = "Mute 10 min" };
    private readonly Button _unmuteButton = new() { Content = "Unmute" };
    private readonly Button _removeButton = new() { Content = "Remove" };
    private readonly Button _nudgeButton = new() { Content = "Nudge" };
    private readonly Button _addButton = new() { Content = "Add member", VerticalAlignment = VerticalAlignment.Bottom };
    private Group _group;
    private GroupManagementRoster? _roster;
    private string? _selectMemberId;
    private string? _selectCandidateId;
    private bool _busy;
    private bool _refreshing;
    private bool _refreshNeeded;
    private bool _syncingControls;
    private bool _closed;

    private GroupManagementPolicy Policy => new(_capabilities, _roster?.Actor, (_rosterList.SelectedItem as MemberItem)?.Member);

    public GroupManagementDialog(AppEnvironment environment, Chat chat, Group group, User @operator)
    {
        _environment = environment;
        _group = group;
        _muteExpiryTimer = new GroupMuteExpiryTimer(SyncGroupSwitches);
        _operator = @operator;
        _capabilities = ProtocolCapabilities.For(environment.Preferences.Protocol);
        _chat = chat;
        _token = _lifetime.Token;
        Title = $"Members · {group.Name}";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Close;
        Resources["ContentDialogMaxWidth"] = 740d;
        Content = BuildContent();
        Opened += Dialog_Opened;
        Closed += Dialog_Closed;
        _rosterList.SelectionChanged += RosterList_SelectionChanged;
        _candidateBox.SelectionChanged += (_, _) => UpdateActionState();
        _newPersonaName.TextChanged += (_, _) => UpdateActionState();
        _groupNameBox.TextChanged += (_, _) => UpdateActionState();
        _cardBox.TextChanged += (_, _) => UpdateActionState();
        _titleBox.TextChanged += (_, _) => UpdateActionState();
        UpdateActionState();
    }

    private ScrollViewer BuildContent()
    {
        var root = new StackPanel { Spacing = 12 };
        _status.IsOpen = false;
        root.Children.Add(_status);

        var groupHeader = new TextBlock
        {
            Text = "Group controls",
            FontSize = 17,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        root.Children.Add(groupHeader);
        root.Children.Add(_actingAs);

        var groupGrid = new Grid { ColumnSpacing = 8 };
        groupGrid.ColumnDefinitions.Add(new ColumnDefinition());
        if (_capabilities.MemberModeration)
        {
            groupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        groupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _groupNameBox.Header = "Group name";
        _groupNameBox.Text = _group.Name;
        groupGrid.Children.Add(_groupNameBox);
        _renameButton.Click += RenameButton_Click;
        Grid.SetColumn(_renameButton, 1);
        groupGrid.Children.Add(_renameButton);
        _wholeMuteSwitch.Header = "Mute all";
        _wholeMuteSwitch.IsOn = _group.WholeMuted;
        _wholeMuteSwitch.Toggled += WholeMuteSwitch_Toggled;
        Grid.SetColumn(_wholeMuteSwitch, 2);
        if (_capabilities.MemberModeration)
        {
            groupGrid.Children.Add(_wholeMuteSwitch);
        }
        root.Children.Add(groupGrid);
        if (_capabilities.AnonymousMessages)
        {
            _anonymousSwitch.Header = "Anonymous messages";
            _anonymousSwitch.IsOn = _group.AnonymousEnabled;
            _anonymousSwitch.Toggled += AnonymousSwitch_Toggled;
            root.Children.Add(_anonymousSwitch);
        }

        root.Children.Add(CreateDivider());
        root.Children.Add(new TextBlock
        {
            Text = "Member roster",
            FontSize = 17,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        root.Children.Add(_rosterList);

        var editorGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        editorGrid.ColumnDefinitions.Add(new ColumnDefinition());
        editorGrid.ColumnDefinitions.Add(new ColumnDefinition());
        editorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        editorGrid.Children.Add(_cardBox);
        Grid.SetColumn(_titleBox, 1);
        editorGrid.Children.Add(_titleBox);
        _applyIdentityButton.Click += ApplyIdentityButton_Click;
        Grid.SetColumn(_applyIdentityButton, 2);
        editorGrid.Children.Add(_applyIdentityButton);
        if (_capabilities.MemberProfiles)
        {
            root.Children.Add(editorGrid);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _toggleAdminButton.Click += ToggleAdminButton_Click;
        _muteButton.Click += MuteButton_Click;
        _unmuteButton.Click += UnmuteButton_Click;
        _removeButton.Click += RemoveButton_Click;
        _nudgeButton.Click += NudgeButton_Click;
        if (_capabilities.MemberModeration)
        {
            actions.Children.Add(_toggleAdminButton);
            actions.Children.Add(_muteButton);
            actions.Children.Add(_unmuteButton);
        }
        actions.Children.Add(_removeButton);
        if (_capabilities.SupportsNudges(ChatScene.Group))
        {
            actions.Children.Add(_nudgeButton);
        }
        if (actions.Children.Count > 0)
        {
            root.Children.Add(actions);
        }

        root.Children.Add(CreateDivider());
        var addGrid = new Grid { ColumnSpacing = 8 };
        addGrid.ColumnDefinitions.Add(new ColumnDefinition());
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _candidateBox.Header = "Add an existing persona";
        _candidateBox.DisplayMemberPath = nameof(PersonaItem.Description);
        addGrid.Children.Add(_candidateBox);
        _addButton.Click += AddButton_Click;
        Grid.SetColumn(_addButton, 1);
        addGrid.Children.Add(_addButton);
        root.Children.Add(addGrid);
        var createGrid = new Grid { ColumnSpacing = 8 };
        createGrid.ColumnDefinitions.Add(new ColumnDefinition());
        createGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        createGrid.Children.Add(_newPersonaName);
        Grid.SetColumn(_createPersona, 1);
        _createPersona.Click += CreatePersona_Click;
        createGrid.Children.Add(_createPersona);
        root.Children.Add(createGrid);
        root.Children.Add(_addHint);

        return new ScrollViewer
        {
            Content = root,
            MaxHeight = 620,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    private static Border CreateDivider() => new()
    {
        Height = 1,
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(40, 128, 128, 128)),
    };

    private async Task RefreshAsync()
    {
        if (_token.IsCancellationRequested) return;
        _refreshNeeded = true;
        if (_busy || _refreshing) return;
        _refreshing = true;
        try
        {
            UpdateActionState();
            do
            {
                _refreshNeeded = false;
                var roster = await GroupManagementRoster.LoadAsync(_environment.Store, _group.Id, _operator.Id, _token);
                _token.ThrowIfCancellationRequested();
                ApplyRoster(roster);
            } while (_refreshNeeded);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _roster = null;
            _rosterList.ItemsSource = null;
            _candidateBox.ItemsSource = null;
            ShowError(exception);
        }
        finally
        {
            _refreshing = false;
            UpdateActionState();
        }
    }

    private void ApplyRoster(GroupManagementRoster roster)
    {
        var previous = _roster;
        _roster = roster;
        if (previous?.Group.Name != roster.Group.Name || !Policy.CanRename)
            _groupNameBox.Text = roster.Group.Name;
        _group = roster.Group;
        Title = $"Members · {_group.Name}";
        SyncGroupSwitches();

        if (_selectMemberId is not null || previous is null || !previous.Members.SequenceEqual(roster.Members))
        {
            var oldTarget = Policy.Target;
            var card = _cardBox.Text;
            var title = _titleBox.Text;
            var selectedId = _selectMemberId ?? oldTarget?.UserId;
            var members = roster.Members.Select(item => new MemberItem(item)).ToList();
            _rosterList.ItemsSource = members;
            _rosterList.SelectedItem = members.FirstOrDefault(item => item.Member.UserId == selectedId);
            if (oldTarget is not null && Policy.Target is { } target && target.UserId == oldTarget.UserId)
            {
                if (Policy.CanEditCard && target.Card == oldTarget.Card) _cardBox.Text = card;
                if (Policy.CanEditTitle && target.Title == oldTarget.Title) _titleBox.Text = title;
            }
            _selectMemberId = null;
        }
        if (_selectCandidateId is not null || previous is null || !previous.Candidates.SequenceEqual(roster.Candidates))
        {
            var candidateId = _selectCandidateId ?? (_candidateBox.SelectedItem as PersonaItem)?.Id;
            var candidates = roster.Candidates.Select(user => new PersonaItem(user)).ToList();
            _candidateBox.ItemsSource = candidates;
            _candidateBox.SelectedItem = candidates.FirstOrDefault(item => item.Id == candidateId) ?? candidates.FirstOrDefault();
            _selectCandidateId = null;
        }
    }

    private void RosterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = _rosterList.SelectedItem as MemberItem;
        _cardBox.Text = selected?.Member.Card ?? "";
        _titleBox.Text = selected?.Member.Title ?? "";
        UpdateActionState();
    }

    private void UpdateActionState()
    {
        if (_closed) return;
        var policy = Policy;
        var selected = policy.Target;
        var ready = !_busy && !_refreshing && !_token.IsCancellationRequested && _roster is not null;
        _actingAs.Text = $"Acting as {_operator.DisplayName} · {_operator.Id}" + (_roster is null ? "" :
            policy.Actor is { } actor ? $" · {actor.Role}" : " · View only. Choose a group member as the sending identity in Account & bot.");
        _rosterList.IsEnabled = ready;
        var canAdd = ready && _roster!.CanAddMember;
        _candidateBox.IsEnabled = canAdd && _candidateBox.Items.Count > 0;
        _addButton.IsEnabled = canAdd && _candidateBox.SelectedItem is PersonaItem;
        _newPersonaName.IsEnabled = canAdd;
        _createPersona.IsEnabled = canAdd && !string.IsNullOrWhiteSpace(_newPersonaName.Text);
        _addHint.Text = _roster is null ? "" : !_roster.HasRoom ? $"Member limit reached ({_group.MaxMemberCount})."
            : _roster.CanAddMember && _roster.Candidates.Count == 0 ? "All personas are members. Create a persona here to add another member." : "";
        _addHint.Visibility = _addHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _groupNameBox.IsEnabled = ready && policy.CanRename;
        _renameButton.IsEnabled = ready && policy.CanRename
            && !string.IsNullOrWhiteSpace(_groupNameBox.Text) && _groupNameBox.Text.Trim() != _group.Name;
        _wholeMuteSwitch.IsEnabled = ready && policy.CanSetWholeMute;
        _anonymousSwitch.IsEnabled = ready && policy.CanSetAnonymous;
        _cardBox.IsEnabled = ready && policy.CanEditCard;
        _titleBox.IsEnabled = ready && policy.CanEditTitle;
        _applyIdentityButton.IsEnabled = ready && policy.GetProfileChanges(_cardBox.Text, _titleBox.Text).HasChanges;
        _toggleAdminButton.IsEnabled = ready && policy.CanManageAdmin;
        _toggleAdminButton.Content = selected?.Role == GroupRole.Admin ? "Remove admin" : "Make admin";
        _muteButton.IsEnabled = ready && policy.CanMute;
        _unmuteButton.IsEnabled = ready && policy.CanMute && selected?.MutedUntil > DateTimeOffset.UtcNow;
        _removeButton.IsEnabled = ready && policy.CanRemove;
        _removeButton.Content = policy.IsSelf ? "Leave group" : "Remove";
        _nudgeButton.IsEnabled = ready && policy.CanNudge;

        ToolTipService.SetToolTip(_groupNameBox, "Group administrators and the owner can rename the group.");
        ToolTipService.SetToolTip(_wholeMuteSwitch, "Group administrators and the owner can mute all members.");
        ToolTipService.SetToolTip(_anonymousSwitch, "Group administrators and the owner can allow anonymous messages in OneBot V11.");
        ToolTipService.SetToolTip(_cardBox, "Edit your own card, or a member with a lower role.");
        ToolTipService.SetToolTip(_titleBox, "Only the group owner can edit member titles.");
        ToolTipService.SetToolTip(_toggleAdminButton, "Only the group owner can manage administrators.");
        ToolTipService.SetToolTip(_muteButton, "Administrators can mute members with a lower role.");
        ToolTipService.SetToolTip(_unmuteButton, "Unmute a muted member with a lower role.");
        ToolTipService.SetToolTip(_removeButton, policy.IsSelf && selected?.Role == GroupRole.Owner
            ? "The owner can disband the group from People & groups." : "Leave the group, or remove a member with a lower role.");
    }

    private void SyncGroupSwitches()
    {
        if (_closed) return;
        _muteExpiryTimer.Schedule(_group);
        _syncingControls = true;
        try
        {
            _wholeMuteSwitch.IsOn = _group.WholeMuted;
            _anonymousSwitch.IsOn = _group.AnonymousEnabled;
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private async void RenameButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Policy.CanRename)
        {
            return;
        }

        var name = _groupNameBox.Text.Trim();
        await RunAsync(() => _environment.Platform.SetGroupNameAsync(_group.Id, _operator.Id, name, _token));
    }

    private async void WholeMuteSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        if (!Policy.CanSetWholeMute || _busy)
        {
            SyncGroupSwitches();
            return;
        }

        var muted = _wholeMuteSwitch.IsOn;
        await RunAsync(() => _environment.Platform.SetWholeMuteAsync(_group.Id, _operator.Id, muted, _token));
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _environment.PropertyChanged += Context_PropertyChanged;
        _environment.PreferencesChanged += Context_Changed;
        _environment.SelectedChatChanged += Context_Changed;
        _environment.Store.Changed += Store_Changed;
        InvalidateContextIfChanged();
        await RefreshAsync();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => Dispose();

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _muteExpiryTimer.Stop();
        _environment.PropertyChanged -= Context_PropertyChanged;
        _environment.PreferencesChanged -= Context_Changed;
        _environment.SelectedChatChanged -= Context_Changed;
        _environment.Store.Changed -= Store_Changed;
        _lifetime.Cancel();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Store_Changed(object? sender, StoreChangedEventArgs args)
    {
        if ((args.Changes & (StoreChangeKind.Users | StoreChangeKind.Members | StoreChangeKind.Groups)) != 0)
            DispatcherQueue.TryEnqueue(async () => await RefreshAsync());
    }

    private void Context_PropertyChanged(object? sender, PropertyChangedEventArgs args) => InvalidateContextIfChanged();
    private void Context_Changed(object? sender, EventArgs args) => InvalidateContextIfChanged();

    private void InvalidateContextIfChanged()
    {
        if (_token.IsCancellationRequested || (_environment.SelectedChat == _chat && _environment.BotPersona?.Id == _chat.SelfId
            && _environment.CurrentPersona?.Id == _operator.Id && _environment.Preferences.Protocol == _capabilities.Protocol)) return;
        _lifetime.Cancel();
        UpdateActionState();
        ShowMessage("The conversation, sending identity or protocol changed. Reopen group members.", InfoBarSeverity.Warning);
    }

    private async void AnonymousSwitch_Toggled(object sender, RoutedEventArgs args)
    {
        if (_syncingControls) return;
        if (_busy || _refreshing || _token.IsCancellationRequested || !Policy.CanSetAnonymous)
        {
            SyncGroupSwitches();
            return;
        }

        var enabled = _anonymousSwitch.IsOn;
        await RunAsync(() => _environment.Platform.SetGroupAnonymousAsync(_group.Id, _operator.Id, enabled, _token));
    }

    private async void CreatePersona_Click(object sender, RoutedEventArgs e)
    {
        if (_roster?.CanAddMember != true || string.IsNullOrWhiteSpace(_newPersonaName.Text)) return;
        await RunAsync(async () =>
        {
            var persona = await _environment.CreatePersonaAsync(_newPersonaName.Text, "", "", makeCurrent: false, cancellationToken: _token);
            _selectCandidateId = persona.Id;
            _newPersonaName.Text = "";
        });
    }

    private async void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if (_roster?.CanAddMember != true || _candidateBox.SelectedItem is not PersonaItem selected)
        {
            ShowMessage("Choose a persona to add.", InfoBarSeverity.Warning);
            return;
        }

        await RunAsync(async () =>
        {
            await _environment.Platform.AddMemberAsync(
                _group.Id,
                selected.Id,
                _operator.Id,
                GroupMemberChangeReason.Administrative,
                _token);
            _selectMemberId = selected.Id;
        });
    }

    private async void ToggleAdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected || !Policy.CanManageAdmin)
        {
            return;
        }

        await RunAsync(() => _environment.Platform.SetAdminAsync(_group.Id, selected.Member.UserId, _operator.Id,
            selected.Member.Role != GroupRole.Admin, _token));
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected || !Policy.CanMute)
        {
            return;
        }

        await RunAsync(() => _environment.Platform.MuteMemberAsync(_group.Id, selected.Member.UserId, _operator.Id,
            TimeSpan.FromMinutes(10), _token));
    }

    private async void UnmuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected || !Policy.CanMute)
        {
            return;
        }

        await RunAsync(() => _environment.Platform.MuteMemberAsync(_group.Id, selected.Member.UserId, _operator.Id, TimeSpan.Zero, _token));
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected || !Policy.CanRemove)
        {
            return;
        }

        await RunAsync(() => _environment.Platform.RemoveMemberAsync(_group.Id, selected.Member.UserId, _operator.Id,
            selected.Member.UserId == _operator.Id ? GroupMemberChangeReason.Voluntary : GroupMemberChangeReason.Administrative, _token));
    }

    private async void ApplyIdentityButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected)
        {
            return;
        }

        var changes = Policy.GetProfileChanges(_cardBox.Text, _titleBox.Text);
        if (!changes.HasChanges)
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (changes.Card is { } card)
            {
                await _environment.Platform.SetMemberCardAsync(_group.Id, selected.Member.UserId, _operator.Id, card, _token);
            }
            if (changes.Title is { } title)
            {
                await _environment.Platform.SetMemberTitleAsync(_group.Id, selected.Member.UserId, _operator.Id, title, _token);
            }
        });
    }

    private async void NudgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMember() is not { } selected || !Policy.CanNudge)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _environment.NudgeAsync(_chat, selected.Member.UserId, _token);
            ShowMessage($"Nudged {selected.User.DisplayName}.", InfoBarSeverity.Success);
        });
    }

    private MemberItem? SelectedMember()
    {
        if (_rosterList.SelectedItem is MemberItem selected)
        {
            return selected;
        }

        ShowMessage("Select a member first.", InfoBarSeverity.Warning);
        return null;
    }

    private async Task RunAsync(Func<Task> action)
    {
        InvalidateContextIfChanged();
        if (_busy || _refreshing || _token.IsCancellationRequested || _roster is null)
        {
            return;
        }

        _busy = true;
        UpdateActionState();
        try
        {
            _status.IsOpen = false;
            await action();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _environment.ReportError("Group management failed", exception);
            ShowError(exception);
        }
        finally
        {
            _busy = false;
            await RefreshAsync();
        }
    }

    private void ShowError(Exception exception)
    {
        _environment.ReportError("Group management failed", exception);
        ShowMessage(exception.Message, InfoBarSeverity.Error);
    }

    private void ShowMessage(string message, InfoBarSeverity severity)
    {
        if (_closed) return;
        _status.Title = severity == InfoBarSeverity.Error ? "Group action failed" : "Group members";
        _status.Message = message;
        _status.Severity = severity;
        _status.IsOpen = true;
    }
}

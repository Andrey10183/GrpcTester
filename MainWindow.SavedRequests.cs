using System.Text.RegularExpressions;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Grpc.Core;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record SavedRequest(string Name, string Note, StatusCode ExpectedStatus, SavedRequestDraft Request);
    private enum SavedRequestAction { Create, Edit, Delete }
    private sealed record PendingSavedRequest(Workspace Workspace, Button Opener, SavedRequestDraft Request,
        SavedRequestAction Action, SavedRequest? Original = null);

    private static readonly StatusCode[] SavedRequestStatuses = Enum.GetValues<StatusCode>();
    private static readonly Geometry SaveRequestIcon = Geometry.Parse("M2 2 H13 L16 5 V16 H2 Z M5 2 V7 H12 V2 M5 16 V10 H13 V16 M10 3.5 V5.5");
    private static readonly Geometry RunSavedRequestsIcon = Geometry.Parse("M4 3 L15 9 L4 15 Z");
    private PendingSavedRequest? _pendingSavedRequest;
    private SavedRequest? _loadedSavedRequest;

    private static string StatusCodeLabel(StatusCode status) =>
        Regex.Replace(status.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();

    private void InitializeSavedRequests()
    {
        SavedRequestsGlyph.Data = StreamSavedRequestsGlyph.Data = SaveRequestIcon;
        SavedRequestStatus.ItemsSource = SavedRequestStatuses.Select(StatusCodeLabel).ToArray();
    }

    private MethodKey? SelectedRequestKey() => _selectedDocument is { } document && _selectedMethod is { } method
        ? MethodKey.Create(document.SourcePath, document.Name, document.Package, method.Service, method.Name)
        : null;

    private bool CanUseSavedRequests => !_isClosed && !_loadingProto && _callCancellation is null &&
        _savedRequestsRun is null && _selectedMethod is not null;

    private void UpdateSavedRequestsAvailability() =>
        SavedRequestsButton.IsEnabled = StreamSavedRequestsButton.IsEnabled = CanUseSavedRequests;

    private static MenuItem CreateSavedRequestMenuItem(object label, Geometry icon, bool destructive = false)
    {
        var item = CreateIconMenuItem(label, icon, destructive);
        item.FontSize = 11;
        item.MinHeight = 24;
        item.Padding = new Thickness(7, 3);
        return item;
    }

    private void RebuildSavedRequestsMenu()
    {
        UpdateSavedRequestsAvailability();
        if (_selectedMethod is not { } method || SelectedRequestKey() is not { } key) return;
        var button = method.ClientStreaming || method.ServerStreaming ? StreamSavedRequestsButton : SavedRequestsButton;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var save = CreateSavedRequestMenuItem("Save current request…", SaveRequestIcon);
        save.Click += (_, _) => ShowSavedRequestDialog(button);
        menu.Items.Add(save);

        var workspace = _activeWorkspace;
        var requests = (workspace.State.SavedRequests ?? []).Where(item => item.Request.Key == key).ToArray();
        var runAll = CreateSavedRequestMenuItem("Run all", RunSavedRequestsIcon);
        runAll.IsEnabled = requests.Length > 0;
        runAll.Click += async (_, _) => await RunSavedRequestsAsync(button, workspace, key, requests);
        menu.Items.Add(runAll);
        if (requests.Length > 0) menu.Items.Add(new Separator());
        foreach (var request in requests)
        {
            var status = StatusCodeLabel(request.ExpectedStatus);
            var caption = new TextBlock
            {
                Text = $"{request.Name} · {status}",
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320
            };
            var item = CreateSavedRequestMenuItem(caption, PreviewFileIcon);
            ToolTip.SetTip(item, new TextBlock
            {
                Text = request.Note.Length > 0
                    ? $"{request.Name}\nExpected: {status}\n{request.Note}"
                    : $"{request.Name}\nExpected: {status}",
                MaxWidth = 340,
                TextWrapping = TextWrapping.Wrap
            });
            var load = CreateSavedRequestMenuItem("Load into editor", ImportWorkspaceIcon);
            load.Click += (_, _) => LoadSavedRequest(workspace, request);
            var edit = CreateSavedRequestMenuItem("Edit details…", RenameWorkspaceIcon);
            edit.Click += (_, _) => ManageSavedRequest(button, workspace, request, SavedRequestAction.Edit);
            var delete = CreateSavedRequestMenuItem("Delete…", TrashIcon, destructive: true);
            delete.Click += (_, _) => ManageSavedRequest(button, workspace, request, SavedRequestAction.Delete);
            item.Items.Add(load);
            item.Items.Add(edit);
            item.Items.Add(delete);
            menu.Items.Add(item);
        }
        button.Flyout = menu;
    }

    private void ShowSavedRequestDialog(Button opener)
    {
        if (!CanUseSavedRequests || _pendingSavedRequest is not null || SaveCurrentRequestDraft() is not { } key) return;

        OpenSavedRequestDialog(new(_activeWorkspace, opener, _requestDrafts[key], SavedRequestAction.Create));
    }

    private void ManageSavedRequest(Button opener, Workspace workspace, SavedRequest saved, SavedRequestAction action)
    {
        if (!CanUseSavedRequests || _pendingSavedRequest is not null || !ReferenceEquals(workspace, _activeWorkspace) ||
            SelectedRequestKey() != saved.Request.Key) return;

        OpenSavedRequestDialog(new(workspace, opener, saved.Request, action, saved));
    }

    private void OpenSavedRequestDialog(PendingSavedRequest pending)
    {
        _pendingSavedRequest = pending;
        var saved = pending.Original;
        var delete = pending.Action == SavedRequestAction.Delete;
        SavedRequestDialogTitle.Text = pending.Action switch
        {
            SavedRequestAction.Edit => "Edit saved request",
            SavedRequestAction.Delete => "Delete saved request?",
            _ => "Save request"
        };
        SavedRequestFields.IsVisible = SaveNamedRequestButton.IsVisible = !delete;
        SavedRequestDeleteMessage.IsVisible = DeleteNamedRequestButton.IsVisible = delete;
        SavedRequestDeleteMessage.Text = delete ? $"Delete “{saved!.Name}” from Saved requests?" : "";
        SavedRequestName.Text = saved?.Name ?? "";
        SavedRequestNote.Text = saved?.Note ?? "";
        SavedRequestStatus.SelectedIndex = Array.IndexOf(SavedRequestStatuses, saved?.ExpectedStatus ?? StatusCode.OK);
        SavedRequestError.IsVisible = false;
        SavedRequestDialog.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_pendingSavedRequest, pending)) return;
            if (delete) SavedRequestCancelButton.Focus();
            else
            {
                SavedRequestName.Focus();
                SavedRequestName.SelectAll();
            }
        });
    }

    private void CloseSavedRequestDialog()
    {
        var pending = _pendingSavedRequest;
        _pendingSavedRequest = null;
        SavedRequestDialog.IsVisible = false;
        pending?.Opener.Focus();
    }

    private void CancelSavedRequest_Click(object? sender, RoutedEventArgs e) => CloseSavedRequestDialog();

    private void SavedRequestDialog_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseSavedRequestDialog();
    }

    private async void ApplySavedRequest_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanUseSavedRequests || _pendingSavedRequest is not { } pending || !ReferenceEquals(pending.Workspace, _activeWorkspace) ||
            SelectedRequestKey() != pending.Request.Key) return;

        var requests = pending.Workspace.State.SavedRequests ??= [];
        var original = pending.Original;
        var existing = original is null ? -1 : requests.FindIndex(item => ReferenceEquals(item, original));
        if (original is not null && existing < 0)
        {
            CloseSavedRequestDialog();
            RebuildSavedRequestsMenu();
            SetStatus("This saved request has changed. Open the menu again.", "WarningBrush");
            return;
        }

        string message;
        if (pending.Action == SavedRequestAction.Delete)
        {
            requests.RemoveAt(existing);
            if (ReferenceEquals(_loadedSavedRequest, original)) ClearLoadedSavedRequest();
            message = $"Deleted saved request “{original!.Name}”";
        }
        else
        {
            var name = SavedRequestName.Text?.Trim() ?? "";
            if (name.Length == 0 || requests.Any(item => !ReferenceEquals(item, original) &&
                    item.Request.Key == pending.Request.Key && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                SavedRequestError.Text = name.Length == 0 ? "Enter a request name." : "This RPC already has a saved request with that name.";
                SavedRequestError.IsVisible = true;
                SavedRequestName.Focus();
                return;
            }

            var index = SavedRequestStatus.SelectedIndex;
            if (index < 0 || index >= SavedRequestStatuses.Length) return;
            var saved = new SavedRequest(name, SavedRequestNote.Text?.Trim() ?? "", SavedRequestStatuses[index], pending.Request);
            if (existing < 0) requests.Add(saved);
            else requests[existing] = saved;
            if (existing < 0 || ReferenceEquals(_loadedSavedRequest, original))
            {
                _loadedSavedRequest = saved;
                SavedRequestCheck.IsVisible = false;
            }
            message = existing < 0 ? $"Saved request “{name}”" : $"Updated saved request “{name}”";
        }
        CloseSavedRequestDialog();
        RebuildSavedRequestsMenu();
        try
        {
            await SaveStateAsync();
            SetStatus(message, "SuccessBrush");
        }
        catch (Exception ex) { SetStatus($"Could not save workspace: {ex.Message}", "ErrorBrush"); }
    }

    private void LoadSavedRequest(Workspace workspace, SavedRequest saved)
    {
        if (!CanUseSavedRequests || !ReferenceEquals(workspace, _activeWorkspace) ||
            _selectedMethod is not { } method || SelectedRequestKey() != saved.Request.Key) return;
        RestoreRequestEditors(method, saved.Request, "");
        _loadedSavedRequest = saved;
        SavedRequestCheck.IsVisible = false;
        var editor = method.ClientStreaming || method.ServerStreaming ? StreamRequestEditor : RequestEditor;
        editor.CaretIndex = 0;
        editor.Focus();
        ScheduleStateSave();
        SetStatus($"Loaded “{saved.Name}” · expected {StatusCodeLabel(saved.ExpectedStatus)}", "SuccessBrush");
    }

    private void ClearLoadedSavedRequest()
    {
        _loadedSavedRequest = null;
        SavedRequestCheck.IsVisible = false;
    }

    private SavedRequest? SavedRequestForCall(ServiceMethod method)
    {
        if (_loadedSavedRequest is not { } saved || SelectedRequestKey() != saved.Request.Key) return null;
        if (!method.ClientStreaming)
        {
            var current = method.ServerStreaming ? StreamRequestEditor.Text : RequestEditor.Text;
            return SameRequestJson(current, saved.Request.Text) ? saved : null;
        }

        SaveCurrentStreamRequest();
        if (saved.Request.StreamMessages is not { } stored || stored.Count != _streamRequests.Count) return null;
        return _streamRequests.Zip(stored, SameRequestJson).All(same => same) ? saved : null;
    }

    private static bool SameRequestJson(string? current, string? saved)
    {
        if (current == saved) return true;
        if (current is null || saved is null) return false;
        try
        {
            using var left = JsonDocument.Parse(current);
            using var right = JsonDocument.Parse(saved);
            return JsonElement.DeepEquals(left.RootElement, right.RootElement);
        }
        catch (JsonException) { return false; }
    }

    private void ShowSavedRequestCheck(SavedRequest saved, StatusCode? actual)
    {
        var expected = StatusCodeLabel(saved.ExpectedStatus);
        var (text, brush) = actual switch
        {
            null => ($"Status check unavailable · expected {expected} · no gRPC status received", "WarningBrush"),
            { } code when code == saved.ExpectedStatus => ($"Status check passed · {expected}", "SuccessBrush"),
            { } code => ($"Status check failed · expected {expected}, received {StatusCodeLabel(code)}", "ErrorBrush")
        };
        SavedRequestCheck.Text = $"{saved.Name} · {text}";
        SavedRequestCheck[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brush);
        SavedRequestCheck.IsVisible = true;
    }
}

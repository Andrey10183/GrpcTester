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
    private CancellationTokenSource? _savedRequestsRun;
    private Button? _savedRequestsRunOpener;

    private async Task RunSavedRequestsAsync(Button opener, Workspace workspace, MethodKey key, SavedRequest[] requests)
    {
        if (!CanUseSavedRequests || _pendingSavedRequest is not null || !ReferenceEquals(workspace, _activeWorkspace) ||
            SelectedRequestKey() != key || _selectedDocument is not { } document || _selectedMethod is not { } method ||
            requests.Length == 0) return;
        if (string.IsNullOrWhiteSpace(AddressBox.Text))
        {
            SetStatus("Enter a server address before running saved requests.", "WarningBrush");
            return;
        }

        var target = CaptureRpcTarget();
        var rpc = new BoundMethod(document, method);
        using var run = new CancellationTokenSource();
        _savedRequestsRun = run;
        _savedRequestsRunOpener = opener;
        UpdateSavedRequestsAvailability();
        SavedRequestsRunMethod.Text = $"{method.Service}/{method.Name} · {target.Address}";
        SavedRequestsRunRows.Children.Clear();
        SavedRequestsRunAction.Content = "Cancel run";
        SavedRequestsRunAction.IsEnabled = true;
        SavedRequestsRunPanel.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (SavedRequestsRunPanel.IsVisible) SavedRequestsRunAction.Focus();
        });

        var completed = 0;
        var passed = 0;
        var mismatched = 0;
        var unavailable = 0;
        try
        {
            foreach (var request in requests)
            {
                if (run.IsCancellationRequested) break;
                SavedRequestsRunProgress.Text = $"Running {completed + 1} of {requests.Length} · {request.Name}";
                var (actual, error) = await RunSavedRequestAsync(rpc, request, target, run.Token);
                if (run.IsCancellationRequested || _isClosed) break;

                var expected = StatusCodeLabel(request.ExpectedStatus);
                if (actual == request.ExpectedStatus)
                {
                    passed++;
                    AddSavedRequestRunRow(request.Name, $"Passed · {expected}", "SuccessBrush");
                }
                else if (actual is { } code)
                {
                    mismatched++;
                    AddSavedRequestRunRow(request.Name, $"Status mismatch · expected {expected}, received {StatusCodeLabel(code)}", "ErrorBrush");
                }
                else
                {
                    unavailable++;
                    AddSavedRequestRunRow(request.Name, $"No gRPC status · expected {expected}" +
                        (error is null ? "" : $" · {error}"), "WarningBrush");
                }
                completed++;
            }

            if (_isClosed) return;
            var summary = $"{passed} passed · {mismatched} mismatched · {unavailable} without status";
            if (run.IsCancellationRequested) summary = $"Run cancelled · {completed} of {requests.Length} completed · {summary}";
            SavedRequestsRunProgress.Text = summary;
            SetStatus(summary, mismatched > 0 ? "ErrorBrush" :
                unavailable > 0 || run.IsCancellationRequested ? "WarningBrush" : "SuccessBrush");
        }
        finally
        {
            _savedRequestsRun = null;
            if (!_isClosed)
            {
                SavedRequestsRunAction.Content = "Close";
                SavedRequestsRunAction.IsEnabled = true;
                SavedRequestsRunAction.Focus();
                UpdateSavedRequestsAvailability();
            }
        }
    }

    private static async Task<(StatusCode? Actual, string? Error)> RunSavedRequestAsync(BoundMethod rpc, SavedRequest saved,
        RpcTarget target, CancellationToken runToken)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        call.CancelAfter(CallTimeout);
        var responseStatus = new GrpcResponseStatus();
        var request = saved.Request;
        var text = SavedRequestText(rpc.Method, request);
        try
        {
            if (rpc.Method.ClientStreaming || rpc.Method.ServerStreaming)
            {
                var messages = request.StreamMessages is { Count: > 0 } tabs ? tabs : [text ?? "{}"];
                await CallNonInteractiveStreamAsync(rpc, text, messages, target, static _ => Task.CompletedTask,
                    call.Token, responseStatus);
            }
            else
                await CallUnaryAsync(rpc, text, target, call.Token, responseStatus);
            call.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            if (call.IsCancellationRequested)
                return (null, runToken.IsCancellationRequested ? null : $"Call timed out after {CallTimeout.TotalSeconds:0} seconds.");
            return (responseStatus.Code, FormatCallError(ex, target.Address));
        }
        return (responseStatus.Code, null);
    }

    private void AddSavedRequestRunRow(string name, string result, string brush)
    {
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        row.Children.Add(new TextBlock
        {
            Text = result, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brush)
        });
        SavedRequestsRunRows.Children.Add(row);
    }

    private void SavedRequestsRunAction_Click(object? sender, RoutedEventArgs e) => CloseOrCancelSavedRequestsRun();

    private void SavedRequestsRunPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseOrCancelSavedRequestsRun();
    }

    private void CloseOrCancelSavedRequestsRun()
    {
        if (_savedRequestsRun is { } run)
        {
            if (run.IsCancellationRequested) return;
            SavedRequestsRunAction.IsEnabled = false;
            SavedRequestsRunProgress.Text = "Cancelling run…";
            run.Cancel();
            return;
        }

        SavedRequestsRunPanel.IsVisible = false;
        _savedRequestsRunOpener?.Focus();
        _savedRequestsRunOpener = null;
    }
}

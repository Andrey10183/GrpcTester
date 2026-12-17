using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Google.Protobuf.Reflection;
using Grpc.Core;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed class ReflectionImport(Workspace workspace, Uri address, GrpcReflectionTransport transport)
    {
        public Workspace Workspace { get; } = workspace;
        public Uri Address { get; } = address;
        public GrpcReflectionTransport Transport { get; } = transport;
        public CancellationTokenSource Cancellation { get; } = new();
        public GrpcReflectionTransport.Catalog? Catalog { get; set; }
        public bool Busy { get; set; }
    }

    private ReflectionImport? _reflectionImport;

    private ReflectionImport? CreateReflectionImport(Workspace workspace)
    {
        if (!CanManageWorkspaces || _reflectionImport is not null) return null;
        if (ReferenceEquals(workspace, _activeWorkspace)) CaptureWorkspace();
        var state = workspace.State;
        Uri address;
        try { address = GrpcTransport.BuildBaseUri(state.Address); }
        catch (InvalidDataException ex) { SetStatus(ex.Message, "ErrorBrush"); return null; }
        var metadata = state.Metadata.Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Select(entry => new GrpcMetadata(entry.Key, entry.Value)).ToArray();
        var certificate = address.Scheme == "https" ? state.ServerCertificate?.DataBase64 : null;
        return new ReflectionImport(workspace, address, new(address, metadata, certificate)) { Busy = true };
    }

    private void OpenReflectionPanel(ReflectionImport import, bool refresh)
    {
        _reflectionImport = import;
        ReflectionTitle.Text = refresh ? "Refresh from server" : "Load from server";
        ReflectionDestination.Text = $"{import.Workspace.Name} · {import.Address.GetLeftPart(UriPartial.Authority)}";
        ReflectionServices.IsVisible = ReflectionLoad.IsVisible = !refresh;
        ReflectionServices.ItemsSource = null;
        ReflectionChanges.IsVisible = false;
        ReflectionChangeList.Text = "";
        ReflectionCancel.Content = "Cancel";
        ReflectionError.Text = "";
        ReflectionActivity.Text = refresh ? "Refreshing schemas and dependencies…" : "Finding services…";
        UpdateReflectionControls();
        ReflectionPanel.IsVisible = true;
        ReflectionCancel.Focus();
    }

    private async Task OpenReflectionAsync(Workspace workspace)
    {
        if (CreateReflectionImport(workspace) is not { } import) return;
        OpenReflectionPanel(import, refresh: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(import.Cancellation.Token);
        timeout.CancelAfter(CallTimeout);
        try
        {
            var catalog = await import.Transport.ListAsync(timeout.Token);
            if (!ReferenceEquals(_reflectionImport, import)) return;
            import.Catalog = catalog;
            ReflectionServices.ItemsSource = catalog.Services;
            if (catalog.Services.Length == 0) ReflectionError.Text = "The server did not list any application services.";
        }
        catch (Exception ex) { ShowReflectionError(import, ex, timeout.IsCancellationRequested); }
        finally
        {
            FinishReflectionOperation(import);
            if (ReferenceEquals(_reflectionImport, import) && import.Catalog is { Services.Length: > 0 })
                ReflectionServices.Focus();
        }
    }

    private async void LoadReflectedServices_Click(object? sender, RoutedEventArgs e)
    {
        if (_reflectionImport is not { Busy: false, Catalog: { } catalog } import ||
            ReflectionServices.SelectedItems?.OfType<string>().ToArray() is not { Length: > 0 } selected) return;

        import.Busy = true;
        ReflectionError.Text = "";
        ReflectionActivity.Text = "Loading schemas and dependencies…";
        UpdateReflectionControls();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(import.Cancellation.Token);
        timeout.CancelAfter(CallTimeout);
        try
        {
            var descriptors = await import.Transport.LoadAsync(catalog.Protocol, selected, timeout.Token);
            if (!ReferenceEquals(_reflectionImport, import)) return;
            var previous = import.Workspace.Documents.ToArray();
            var documents = await Task.Run(() => CreateReflectionDocuments(import.Address, selected, descriptors, previous), timeout.Token);
            if (!ReferenceEquals(_reflectionImport, import)) return;
            ApplyProtoDocuments(import.Workspace, documents);
            CloseReflectionPanel();
            try
            {
                await SaveStateAsync();
                var services = selected.Length == 1 ? "service" : "services";
                SetStatus($"Loaded {selected.Length} {services} from {import.Address.Authority} into “{import.Workspace.Name}”", "SuccessBrush");
            }
            catch (Exception ex) { SetStatus($"Schemas loaded, but could not save workspace: {ex.Message}", "WarningBrush"); }
        }
        catch (Exception ex) { ShowReflectionError(import, ex, timeout.IsCancellationRequested); }
        finally { FinishReflectionOperation(import); }
    }

    private async Task RefreshReflectionAsync(Workspace workspace)
    {
        if (CreateReflectionImport(workspace) is not { } import) return;
        var previous = workspace.Documents.Where(document => document.Reflection?.Address == import.Address.AbsoluteUri).ToArray();
        if (previous.Length == 0)
        {
            import.Cancellation.Dispose();
            SetStatus($"No reflection schemas loaded from {import.Address.Authority} in “{workspace.Name}”", "WarningBrush");
            return;
        }

        var services = previous.SelectMany(document => document.Reflection!.Services).Distinct(StringComparer.Ordinal).ToArray();
        OpenReflectionPanel(import, refresh: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(import.Cancellation.Token);
        timeout.CancelAfter(CallTimeout);
        try
        {
            var catalog = await import.Transport.ListAsync(timeout.Token);
            var advertised = catalog.Services.ToHashSet(StringComparer.Ordinal);
            var retained = services.Where(advertised.Contains).ToArray();
            var roots = previous.Select(document => document.Reflection!.RootName).Distinct(StringComparer.Ordinal).ToArray();
            var descriptors = await import.Transport.LoadAsync(catalog.Protocol, retained, timeout.Token, roots);
            timeout.Token.ThrowIfCancellationRequested();
            var (documents, summary) = await Task.Run(() =>
            {
                var previousFiles = previous.Select(document => DecodeReflectionDescriptors(document.Reflection!)).ToArray();
                var additions = FindAddedReflectionServices(previousFiles, descriptors, roots, retained, advertised);
                var selected = retained.Concat(additions).Distinct(StringComparer.Ordinal).ToArray();
                var updated = CreateReflectionDocuments(import.Address, selected, descriptors, previous, replaceSelection: true);
                return (updated, SummarizeReflectionChanges(previous, previousFiles, updated, descriptors));
            }, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            ApplyRefreshedReflection(workspace, previous, documents);
            ReflectionTitle.Text = "Schema changes";
            ReflectionActivity.Text = "";
            ReflectionChangeList.Text = summary;
            ReflectionChanges.IsVisible = true;
            ReflectionCancel.Content = "Close";
            try
            {
                await SaveStateAsync();
                SetStatus($"Refreshed reflection schemas in “{workspace.Name}”", "SuccessBrush");
            }
            catch (Exception ex) { SetStatus($"Schemas refreshed, but could not save workspace: {ex.Message}", "WarningBrush"); }
        }
        catch (Exception ex) { ShowReflectionError(import, ex, timeout.IsCancellationRequested); }
        finally { FinishReflectionOperation(import); }
    }

    private static IEnumerable<string> FindAddedReflectionServices(
        IEnumerable<Dictionary<string, FileDescriptorProto>> previousFiles,
        Dictionary<string, GrpcReflectionTransport.Descriptor> received, IReadOnlyList<string> roots,
        IReadOnlyList<string> retained, HashSet<string> advertised)
    {
        static IEnumerable<string> ServiceNames(FileDescriptorProto file) =>
            file.Services.Select(service => GrpcReflectionTransport.ServiceName(file.Package, service.Name));

        var known = previousFiles.SelectMany(files => files.Values).SelectMany(ServiceNames).ToHashSet(StringComparer.Ordinal);
        var rootSet = roots.ToHashSet(StringComparer.Ordinal);
        var retainedSet = retained.ToHashSet(StringComparer.Ordinal);
        return received.Values.Select(descriptor => descriptor.File)
            .Select(file => (file.Name, Services: ServiceNames(file).ToArray()))
            .Where(file => rootSet.Contains(file.Name) || file.Services.Any(retainedSet.Contains))
            .SelectMany(file => file.Services)
            .Where(service => advertised.Contains(service) && !known.Contains(service));
    }

    private void ApplyRefreshedReflection(Workspace workspace, IReadOnlyList<ProtoDocument> previous,
        IReadOnlyList<ProtoDocument> updated)
    {
        var active = ReferenceEquals(workspace, _activeWorkspace);
        if (active) CaptureWorkspace();
        var state = workspace.State;
        var newFilesByService = updated.SelectMany(document =>
            document.Reflection!.Services.Select(service => (service, document)))
            .ToDictionary(item => item.service, item => item.document, StringComparer.Ordinal);

        ProtoDocument? FindRefreshedFile(MethodKey key)
        {
            var service = GrpcReflectionTransport.ServiceName(key.Package, key.Service);
            return previous.Any(document => key.MatchesDocument(document) &&
                document.Reflection!.Services.Contains(service, StringComparer.Ordinal))
                ? newFilesByService.GetValueOrDefault(service)
                : null;
        }

        var drafts = new Dictionary<MethodKey, SavedRequestDraft>();
        if (state.RequestDraft is { } legacy) drafts[legacy.Key] = legacy;
        foreach (var draft in state.RequestDrafts ?? []) drafts[draft.Key] = draft;
        foreach (var draft in drafts.Values.ToArray())
        {
            if (FindRefreshedFile(draft.Key) is not { } file || file.SourcePath == draft.SourcePath) continue;
            drafts.Remove(draft.Key);
            var updatedDraft = draft with { SourcePath = file.SourcePath, FileName = file.Name };
            drafts[updatedDraft.Key] = updatedDraft;
        }
        state.RequestDrafts = drafts.Values.ToList();

        if (state.SavedRequests is { } savedRequests)
        {
            for (var index = 0; index < savedRequests.Count; index++)
            {
                var saved = savedRequests[index];
                if (FindRefreshedFile(saved.Request.Key) is { } file && file.SourcePath != saved.Request.SourcePath)
                    savedRequests[index] = saved with { Request = saved.Request with { SourcePath = file.SourcePath, FileName = file.Name } };
            }
        }

        var selected = state.SelectedMethod ?? state.RequestDraft?.Key;
        var refreshSelection = false;
        if (selected is not null && previous.Any(selected.MatchesDocument))
        {
            refreshSelection = true;
            var file = FindRefreshedFile(selected);
            state.SelectedMethod = file is not null && FindMethod(file, selected) is not null
                ? MethodKey.Create(file.SourcePath, file.Name, file.Package, selected.Service, selected.Method)
                : null;
        }
        else state.SelectedMethod = selected;
        state.RequestDraft = null;

        var newFilesByRoot = updated.ToDictionary(document => document.Reflection!.RootName, StringComparer.Ordinal);
        var documents = workspace.Documents.Select(document => previous.Contains(document)
            ? newFilesByRoot.GetValueOrDefault(document.Reflection!.RootName)
            : document).OfType<ProtoDocument>().ToList();
        documents.AddRange(updated.Except(documents));
        workspace.Documents.Clear();
        workspace.Documents.AddRange(documents);
        state.Protos = GetSavedProtos(workspace);

        if (active)
        {
            _requestDrafts.Clear();
            foreach (var (key, draft) in drafts) _requestDrafts[key] = draft;
            if (refreshSelection)
            {
                ClearMethodSelection();
                RestoreSelectedMethod(state.SelectedMethod);
            }
        }
        RenderProtoTree();
    }

    private static List<ProtoDocument> CreateReflectionDocuments(Uri address, IReadOnlyList<string> selected,
        Dictionary<string, GrpcReflectionTransport.Descriptor> received, IReadOnlyList<ProtoDocument> previous,
        bool replaceSelection = false)
    {
        var descriptors = received.ToDictionary(entry => entry.Key, entry => entry.Value.File, StringComparer.Ordinal);
        var pending = selected.ToHashSet(StringComparer.Ordinal);
        var documents = new List<ProtoDocument>();
        foreach (var (rootName, root) in descriptors)
        {
            var available = root.Services.Select(service => GrpcReflectionTransport.ServiceName(root.Package, service.Name)).ToArray();
            var services = available.Where(pending.Contains).ToHashSet(StringComparer.Ordinal);
            if (services.Count == 0) continue;
            pending.ExceptWith(services);

            var existing = previous.FirstOrDefault(document => document.Reflection is { } reflection &&
                reflection.Address == address.AbsoluteUri && reflection.RootName == rootName);
            if (existing?.Reflection is { } old && !replaceSelection) services.UnionWith(old.Services.Where(available.Contains));
            var snapshots = DescriptorClosure(rootName, descriptors)
                .ToDictionary(name => name, name => received[name].Base64, StringComparer.Ordinal);
            var schema = new ReflectionSchema(address.AbsoluteUri, rootName, available.Where(services.Contains).ToArray(), snapshots);
            var identity = existing?.SourcePath ?? "reflection:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{address.AbsoluteUri}\n{rootName}")));
            var name = rootName.Replace('\\', '/').Split('/').Last();
            if (name.Length == 0 || name is "." or ".." || name.Contains(':') || name.Any(char.IsControl))
                throw new InvalidDataException($"Invalid reflection file name '{rootName}'.");
            documents.Add(BuildReflectionProto(name, identity, schema, descriptors));
        }
        if (pending.Count > 0) throw new InvalidDataException($"Missing reflection services: {string.Join(", ", pending)}");
        return documents;
    }

    private void ShowReflectionError(ReflectionImport import, Exception error, bool timedOut)
    {
        if (!ReferenceEquals(_reflectionImport, import)) return;
        ReflectionError.Text = error is RpcException { StatusCode: StatusCode.Unimplemented }
            ? "This server does not expose gRPC reflection."
            : timedOut && error is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled }
                ? "The reflection request timed out."
                : FormatCallError(error, import.Address.AbsoluteUri);
    }

    private void FinishReflectionOperation(ReflectionImport import)
    {
        if (!ReferenceEquals(_reflectionImport, import)) return;
        import.Busy = false;
        ReflectionActivity.Text = "";
        UpdateReflectionControls();
    }

    private void ReflectionServices_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateReflectionControls();

    private void UpdateReflectionControls()
    {
        if (_reflectionImport is not { } import) return;
        ReflectionServices.IsEnabled = !import.Busy;
        ReflectionLoad.IsEnabled = !import.Busy && ReflectionServices.SelectedItems is { Count: > 0 };
    }

    private void CancelReflection_Click(object? sender, RoutedEventArgs e) => CloseReflectionPanel();

    private void ReflectionPanel_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseReflectionPanel();
    }

    private void CloseReflectionPanel()
    {
        if (_reflectionImport is not { } import) return;
        _reflectionImport = null;
        import.Cancellation.Cancel();
        import.Cancellation.Dispose();
        ReflectionPanel.IsVisible = false;
        if (!_isClosed) WorkspacesMenuButton.Focus();
    }
}

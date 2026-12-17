using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace GrpcTester;

public partial class MainWindow
{
    private const int WorkspaceTransferVersion = 1;
    private const int ReflectionTransferVersion = 2;
    private const string WorkspaceSourcePrefix = "workspace:";
    private const string WorkspaceExtension = "grpcworkspace";
    private static readonly FilePickerFileType WorkspaceFileType = new("gRPC Tester workspace")
    {
        Patterns = [$"*.{WorkspaceExtension}"]
    };
    private bool _transferringWorkspace;

    private sealed class WorkspaceTransfer
    {
        public required int Version { get; init; }
        public required string Name { get; init; }
        public required WorkspaceState State { get; init; }
    }

    private static bool IsWorkspaceSource(string? path) =>
        path?.StartsWith(WorkspaceSourcePrefix, StringComparison.Ordinal) == true;

    private static WorkspaceTransfer CreateWorkspaceTransfer(Workspace workspace)
    {
        var state = workspace.State;
        var paths = new Dictionary<MethodKey, string>();
        var protos = new List<SavedProto>(state.Protos.Count);

        foreach (var proto in state.Protos)
        {
            var path = WorkspaceSourcePrefix + protos.Count.ToString(CultureInfo.InvariantCulture);
            paths.Add(MethodKey.Create(proto.SourcePath, proto.Name, "", "", ""), path);
            protos.Add(new SavedProto { Name = proto.Name, SourcePath = path, Content = proto.Content, Imports = proto.Imports,
                Reflection = proto.Reflection });
        }

        string? PortablePath(MethodKey key) => paths.GetValueOrDefault(key with { Package = "", Service = "", Method = "" });

        var drafts = new List<SavedRequestDraft>();
        foreach (var draft in state.RequestDrafts ?? [])
            if (PortablePath(draft.Key) is { } path) drafts.Add(draft with { SourcePath = path });
        if (state.RequestDraft is { } legacy && PortablePath(legacy.Key) is { } legacyPath &&
            !(state.RequestDrafts ?? []).Any(draft => draft.Key == legacy.Key))
            drafts.Add(legacy with { SourcePath = legacyPath });

        var savedRequests = new List<SavedRequest>();
        foreach (var request in state.SavedRequests ?? [])
            if (PortablePath(request.Request.Key) is { } path)
                savedRequests.Add(request with { Request = request.Request with { SourcePath = path } });

        MethodKey? selected = null;
        if ((state.SelectedMethod ?? state.RequestDraft?.Key) is { } method && PortablePath(method) is { } selectedPath)
            selected = method with { SourcePath = selectedPath, FileName = null };

        return new WorkspaceTransfer
        {
            Version = protos.Any(proto => proto.Reflection is not null) ? ReflectionTransferVersion : WorkspaceTransferVersion,
            Name = workspace.Name,
            State = new WorkspaceState
            {
                Address = state.Address,
                StackEditors = state.StackEditors,
                EditorSplits = state.EditorSplits,
                Metadata = state.Metadata,
                ServerCertificate = state.ServerCertificate,
                Protos = protos,
                RequestDrafts = drafts,
                SavedRequests = savedRequests.Count > 0 ? savedRequests : null,
                SelectedMethod = selected
            }
        };
    }

    private static Workspace ReadWorkspaceTransfer(WorkspaceTransfer transfer)
    {
        if (transfer.Version is not (WorkspaceTransferVersion or ReflectionTransferVersion))
            throw new InvalidDataException($"Workspace file version {transfer.Version} is unsupported.");
        if (string.IsNullOrWhiteSpace(transfer.Name) || transfer.State is not { } state ||
            state.Protos is null || state.Address is null || state.RequestDraft is not null ||
            state.Metadata is null || state.Metadata.Any(entry => entry is null || entry.Key is null || entry.Value is null))
            throw new InvalidDataException("The workspace file is missing required data.");

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var proto in state.Protos)
        {
            if (proto is null || !IsWorkspaceSource(proto.SourcePath) ||
                !int.TryParse(proto.SourcePath.AsSpan(WorkspaceSourcePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                !sources.Add(proto.SourcePath!) || string.IsNullOrWhiteSpace(proto.Name) ||
                proto.Name is "." or ".." || proto.Name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                proto.Name.Any(char.IsControl) || proto.Content is null || proto.Imports?.Values.Any(value => value is null) == true)
                throw new InvalidDataException("The workspace contains an invalid .proto entry.");
        }

        bool ValidKey(MethodKey key) =>
            key.SourcePath is { } path && sources.Contains(path) &&
            key.FileName is null && key.Package is not null &&
            !string.IsNullOrWhiteSpace(key.Service) && !string.IsNullOrWhiteSpace(key.Method);

        if ((state.SelectedMethod is { } method && !ValidKey(method)) ||
            (state.RequestDrafts?.Any(draft => draft is null || !ValidKey(draft.Key) ||
                draft.StreamMessages?.Any(message => message is null) == true) ?? false))
            throw new InvalidDataException("The workspace contains an invalid saved method or request draft.");

        if (state.SavedRequests?.Any(saved => saved is null || string.IsNullOrWhiteSpace(saved.Name) ||
                saved.Note is null || !Enum.IsDefined(saved.ExpectedStatus) ||
                saved.Request is not { } request || !ValidKey(request.Key) ||
                request.StreamMessages?.Any(message => message is null) == true ||
                (request.Text is null && request.StreamMessages is not { Count: > 0 })) == true)
            throw new InvalidDataException("The workspace contains an invalid saved request.");

        if (state.ServerCertificate is { } saved)
        {
            if (string.IsNullOrWhiteSpace(saved.Name) || string.IsNullOrWhiteSpace(saved.DataBase64))
                throw new InvalidDataException("The workspace contains an incomplete certificate.");
            using var certificate = LoadCertificate(Convert.FromBase64String(saved.DataBase64));
            saved.DataBase64 = Convert.ToBase64String(certificate.RawData);
        }

        var workspace = new Workspace { Name = transfer.Name.Trim(), State = state };
        foreach (var proto in state.Protos)
        {
            try { workspace.Documents.Add(ReadSavedProto(proto, state.Protos)); }
            catch (Exception ex) { throw new InvalidDataException($"Could not load {proto.Name}: {ex.Message}", ex); }
        }
        return workspace;
    }

    private async Task ExportWorkspaceAsync(Workspace workspace)
    {
        if (!CanManageWorkspaces || _transferringWorkspace) return;
        _transferringWorkspace = true;
        try
        {
            var fileName = new string(workspace.Name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c)
                .ToArray()).Trim(' ', '.');
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export workspace “{workspace.Name}”",
                SuggestedFileName = string.IsNullOrEmpty(fileName) ? "workspace" : fileName,
                DefaultExtension = WorkspaceExtension,
                FileTypeChoices = [WorkspaceFileType],
                ShowOverwritePrompt = true
            });
            if (file is null) return;
            using (file)
            {
                if (_isClosed || !_workspaces.Contains(workspace)) return;
                if (ReferenceEquals(workspace, _activeWorkspace)) CaptureWorkspace();
                var json = JsonSerializer.Serialize(CreateWorkspaceTransfer(workspace), StateJsonOptions);
                if (file.TryGetLocalPath() is { } path)
                {
                    if (string.Equals(Path.GetFullPath(path), _statePath, SourcePathComparison))
                        throw new IOException("Choose a different file from the application settings file.");
                    await WriteJsonFileAsync(path, json);
                }
                else
                {
                    var utf8 = Encoding.UTF8.GetBytes(json);
                    await using var output = await file.OpenWriteAsync();
                    if (output.CanSeek) output.SetLength(0);
                    await output.WriteAsync(utf8);
                }
            }
            if (!_isClosed) SetStatus($"Exported workspace “{workspace.Name}”", "SuccessBrush");
        }
        catch (Exception ex) { if (!_isClosed) SetStatus($"Could not export workspace: {ex.Message}", "ErrorBrush"); }
        finally { _transferringWorkspace = false; }
    }

    private async Task ImportWorkspaceAsync()
    {
        if (!CanManageWorkspaces || _transferringWorkspace) return;
        _transferringWorkspace = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import a gRPC Tester workspace",
                AllowMultiple = false,
                FileTypeFilter = [WorkspaceFileType]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            await using var input = await file.OpenReadAsync();
            var transfer = await JsonSerializer.DeserializeAsync<WorkspaceTransfer>(input) ??
                throw new InvalidDataException("The workspace file is empty.");
            var workspace = await Task.Run(() => ReadWorkspaceTransfer(transfer));
            if (_isClosed) return;
            AddImportedWorkspace(workspace);
            try { await SaveStateAsync(); }
            catch (Exception ex)
            {
                SetStatus($"Workspace imported, but could not save it locally: {ex.Message}", "WarningBrush");
                return;
            }
            SetStatus($"Imported workspace “{workspace.Name}”", "SuccessBrush");
        }
        catch (Exception ex) { if (!_isClosed) SetStatus($"Could not import workspace: {ex.Message}", "ErrorBrush"); }
        finally { _transferringWorkspace = false; }
    }

    private void AddImportedWorkspace(Workspace workspace)
    {
        var name = workspace.Name;
        var existingNames = _workspaces.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int suffix = 2; existingNames.Contains(workspace.Name); suffix++)
            workspace.Name = $"{name} ({suffix})";
        _workspaces.Add(workspace);
        if (CanManageWorkspaces) ActivateWorkspace(workspace);
        RenderProtoTree();
    }
}

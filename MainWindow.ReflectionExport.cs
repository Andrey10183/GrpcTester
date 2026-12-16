using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace GrpcTester;

public partial class MainWindow
{
    private ReflectionSchema? _protoPreviewReflection;

    private async void SaveReflectedProto_Click(object? sender, RoutedEventArgs e)
    {
        if (_protoPreviewReflection is not { } schema || !ProtoPreviewSave.IsEnabled) return;
        ProtoPreviewSave.IsEnabled = false;
        ProtoExportStatus.Text = "";
        ToolTip.SetTip(ProtoExportStatus, null);
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose a folder for the .proto files",
                AllowMultiple = false
            });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            if (_isClosed || !ReferenceEquals(_protoPreviewReflection, schema)) return;
            var parent = folder.TryGetLocalPath() ?? throw new IOException("Choose a local folder for the .proto files.");
            var (destination, rootFile) = await Task.Run(() => ExportReflectionFilesAsync(schema, parent));
            if (_isClosed) return;
            if (ReferenceEquals(_protoPreviewReflection, schema))
            {
                ProtoExportStatus.Text = $"Saved to {Path.GetFileName(destination)}";
                ToolTip.SetTip(ProtoExportStatus, Path.Combine(destination, rootFile));
            }
            SetStatus($"Open {Path.Combine(destination, rootFile)} to load the exported schema", "SuccessBrush");
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            if (ReferenceEquals(_protoPreviewReflection, schema))
            {
                ProtoExportStatus.Text = "Save failed";
                ToolTip.SetTip(ProtoExportStatus, ex.Message);
            }
            SetStatus($"Could not save .proto files: {ex.Message}", "ErrorBrush");
        }
        finally { if (!_isClosed) ProtoPreviewSave.IsEnabled = true; }
    }

    private static async Task<(string Directory, string RootFile)> ExportReflectionFilesAsync(ReflectionSchema schema, string parent)
    {
        var descriptors = DecodeReflectionDescriptors(schema);
        var dependencies = DescriptorClosure(schema.RootName, descriptors).Skip(1).ToArray();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in dependencies)
        {
            var path = ReflectionExportPath(name);
            if (!files.TryAdd(path, ReflectedProtoSource.Render(descriptors[name])))
                throw new InvalidDataException($"Import paths collide on a case-insensitive filesystem: '{name}'.");
        }

        var rootFile = ReflectionExportPath(schema.RootName).Split('/')[^1];
        var baseName = Path.GetFileNameWithoutExtension(rootFile);
        var extension = Path.GetExtension(rootFile);
        var topLevelNames = files.Keys.Select(path => path.Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Open .proto resolves import paths from the entry file's directory.
        for (var suffix = 2; topLevelNames.Contains(rootFile); suffix++)
            rootFile = $"{baseName}-{suffix}{extension}";
        files.Add(rootFile, ReflectedProtoSource.Render(descriptors[schema.RootName]));

        var staging = Path.Combine(parent, $".grpc-tester-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (relativePath, text) in files)
            {
                var path = Path.Combine(staging, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text).ConfigureAwait(false);
            }

            var name = $"{baseName}-proto";
            for (var suffix = 1; ; suffix++)
            {
                var destination = Path.Combine(parent, suffix == 1 ? name : $"{name}-{suffix}");
                if (Directory.Exists(destination) || File.Exists(destination)) continue;
                try
                {
                    Directory.Move(staging, destination);
                    return (destination, rootFile);
                }
                catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { }
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static string ReflectionExportPath(string name)
    {
        if (name.Split('/').Any(part => part.Length == 0 || part is "." or ".." ||
            part[^1] is ' ' or '.' || part.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c))))
            throw new InvalidDataException($"Invalid reflection import path '{name}'.");
        return name;
    }
}

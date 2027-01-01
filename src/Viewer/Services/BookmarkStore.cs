using System.IO;
using System.Text.Json;
using Viewer.Models;

namespace Viewer.Services;

public sealed class BookmarkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Viewer",
        "bookmarks.json");

    public List<Bookmark> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return [];

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<List<Bookmark>>(json) ?? [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyCollection<Bookmark> bookmarks)
    {
        var directory = Path.GetDirectoryName(_filePath)
            ?? throw new InvalidOperationException("The bookmark directory could not be determined.");

        Directory.CreateDirectory(directory);
        var temporaryPath = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(bookmarks, JsonOptions);
        File.WriteAllText(temporaryPath, json);

        if (File.Exists(_filePath))
            File.Move(temporaryPath, _filePath, overwrite: true);
        else
            File.Move(temporaryPath, _filePath);
    }
}

using System.Text;
using System.Text.Json;

namespace Livenook.Core;

internal static class LocalJsonFile
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string DefaultPath(string fileName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Livenook", fileName);

    public static T? Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path, Utf8NoBom), Options);

    // Settings can fall back to defaults. Favorites must propagate errors to protect the original file.
    public static T? ReadSettings<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? Read<T>(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void SaveSettings<T>(string path, T value)
    {
        try
        {
            WriteAtomic(path, value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the in-memory settings usable when the local directory is read-only.
        }
    }

    public static void WriteAtomic<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(value, Options) + "\n";
        try
        {
            File.WriteAllText(temp, json, Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve the original write error for the caller.
            }

            throw;
        }
    }
}

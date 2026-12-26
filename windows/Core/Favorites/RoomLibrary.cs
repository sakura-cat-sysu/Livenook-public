using System.Text.Json.Serialization;

namespace Livenook.Core.Favorites;

public sealed record SavedRoom(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("address")] string Address
);

/// <summary>
/// Atomic favorites storage compatible with macOS `收藏夹.json` schema.
/// Safety invariant: if the existing file is corrupted or unreadable, LoadError is retained
/// and any subsequent write refuses to overwrite the damaged file.
/// </summary>
public sealed class RoomLibrary
{
    public const string FileName = "收藏夹.json";
    public const int MaxRoomNameLength = 60;

    private List<SavedRoom> _rooms = [];

    public RoomLibrary(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? GetDefaultPath() : filePath;
        LoadInitial();
    }

    public string FilePath { get; }

    public IReadOnlyList<SavedRoom> Rooms => _rooms;

    public Exception? LoadError { get; private set; }

    public static string GetDefaultPath() => LocalJsonFile.DefaultPath(FileName);

    public SavedRoom? FindRoom(RoomLink? link)
    {
        if (link is null)
        {
            return null;
        }

        return _rooms.FirstOrDefault(r => string.Equals(r.Address, link.Address, StringComparison.Ordinal));
    }

    /// <summary>
    /// Adds, renames, or removes (when name is null) a saved room.
    /// Changes become visible in memory only after a successful atomic write.
    /// </summary>
    public void Update(RoomLink link, string? name)
    {
        EnsureWritable();

        var items = new List<SavedRoom>(_rooms);
        var idx = items.FindIndex(r => string.Equals(r.Address, link.Address, StringComparison.Ordinal));
        if (name is not null)
        {
            var entry = new SavedRoom(NormalizeName(name, link), link.Address);
            if (idx >= 0)
            {
                items[idx] = entry;
            }
            else
            {
                items.Insert(0, entry);
            }
        }
        else if (idx >= 0)
        {
            items.RemoveAt(idx);
        }

        Save(items);
    }

    private void LoadInitial()
    {
        try
        {
            var loaded = LocalJsonFile.Read<List<SavedRoom>>(FilePath);
            if (loaded is null || loaded.Any(room =>
                room is null || room.Name is null || RoomLink.Parse(room.Address) is null))
            {
                throw new InvalidDataException("收藏夹内容不完整或房间地址无效。");
            }

            _rooms = loaded;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // First launch, before the first favorite has been saved.
        }
        catch (Exception ex)
        {
            LoadError = ex;
        }
    }

    private void EnsureWritable()
    {
        if (LoadError is not null)
        {
            throw new InvalidOperationException(
                $"本机收藏夹文件读取失败，已阻止覆写以保护原数据：{LoadError.Message}",
                LoadError
            );
        }
    }

    private void Save(List<SavedRoom> items)
    {
        LocalJsonFile.WriteAtomic(FilePath, items);
        _rooms = items;
    }

    private static string NormalizeName(string? rawName, RoomLink link)
    {
        var collapsed = string.Join(
            ' ',
            (rawName ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        ).Trim();

        if (string.IsNullOrEmpty(collapsed))
        {
            return $"{link.Platform} {link.Code}";
        }

        return collapsed.Length <= MaxRoomNameLength ? collapsed : collapsed[..MaxRoomNameLength];
    }
}

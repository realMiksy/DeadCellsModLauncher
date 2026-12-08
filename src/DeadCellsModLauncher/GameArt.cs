using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DcmmInstaller;

/// <summary>
/// Reads artwork straight out of the player's own Dead Cells install.
/// </summary>
/// <remarks>
/// Everything that uses the launcher already has the game, so the art is taken from it at run
/// time instead of being copied into the launcher: it is always the full-resolution original, it
/// always matches the installed game version, and the launcher stays small. If anything is
/// missing (game folder not found yet, an older or newer archive layout), each accessor returns
/// null and the launcher keeps its built-in look.
///
/// Two formats are involved:
///   * res.pak - Heaps "PAK" archive: "PAK", version byte, int32 header size, int32 data size,
///     a 64-character stamp (version 1), then a tree of entries. A file entry is
///     (name, flags, int32 offset from header end, int32 size, int32 checksum).
///   * *.atlas  - "BATL", texture name, then per sprite: name, int16 frame,
///     uint16 x, y, w, h, offsetX, offsetY, originalW, originalH.
/// </remarks>
internal sealed class GameArt
{
    private readonly string _pakPath;
    private readonly Dictionary<string, (long Offset, int Size)> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapSource?> _imageCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, Int32Rect>> _atlasCache = new(StringComparer.Ordinal);

    private GameArt(string pakPath) => _pakPath = pakPath;

    public string GameRoot => Path.GetDirectoryName(_pakPath)!;

    /// <summary>Opens the archive index of a Dead Cells install, or returns null.</summary>
    public static GameArt? TryOpen(string? gameRoot)
    {
        if (string.IsNullOrWhiteSpace(gameRoot))
            return null;

        var pak = Path.Combine(gameRoot, "res.pak");
        if (!File.Exists(pak))
            return null;

        try
        {
            var art = new GameArt(pak);
            art.ReadIndex();
            return art._entries.Count > 0 ? art : null;
        }
        catch
        {
            return null;
        }
    }

    private void ReadIndex()
    {
        using var fs = new FileStream(_pakPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);
        if (Encoding.ASCII.GetString(br.ReadBytes(3)) != "PAK")
            throw new InvalidDataException("not a PAK archive");

        var version = br.ReadByte();
        var headerSize = br.ReadInt32();
        br.ReadInt32(); // data size
        if (version >= 1)
            br.ReadBytes(64); // content stamp

        ReadEntry(br, string.Empty, headerSize, depth: 0);
    }

    private void ReadEntry(BinaryReader br, string prefix, long headerSize, int depth)
    {
        if (depth > 32)
            throw new InvalidDataException("archive tree too deep");

        var name = Encoding.UTF8.GetString(br.ReadBytes(br.ReadByte()));
        var flags = br.ReadByte();
        var full = prefix.Length == 0 ? name : prefix + "/" + name;

        if ((flags & 1) != 0)
        {
            var count = br.ReadInt32();
            for (var i = 0; i < count; i++)
                ReadEntry(br, full, headerSize, depth + 1);
            return;
        }

        long position = (flags & 2) != 0 ? (long)br.ReadDouble() : br.ReadInt32();
        var size = br.ReadInt32();
        br.ReadInt32(); // checksum
        _entries[full] = (headerSize + position, size);
    }

    public bool Contains(string name) => _entries.ContainsKey(name);

    public IEnumerable<string> List(string prefix) =>
        _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal);

    private byte[]? ReadBytes(string name)
    {
        if (!_entries.TryGetValue(name, out var e) || e.Size <= 0 || e.Size > 64 * 1024 * 1024)
            return null;

        using var fs = new FileStream(_pakPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(e.Offset, SeekOrigin.Begin);
        var buf = new byte[e.Size];
        var read = 0;
        while (read < buf.Length)
        {
            var n = fs.Read(buf, read, buf.Length - read);
            if (n <= 0) return null;
            read += n;
        }
        return buf;
    }

    /// <summary>A whole PNG from the archive, e.g. "textures/loadingScreens/Throne.png".</summary>
    public BitmapSource? Image(string name)
    {
        if (_imageCache.TryGetValue(name, out var cached))
            return cached;

        BitmapSource? image = null;
        try
        {
            var bytes = ReadBytes(name);
            if (bytes != null)
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                image = bmp;
            }
        }
        catch
        {
            image = null;
        }

        _imageCache[name] = image;
        return image;
    }

    /// <summary>One sprite from an atlas, e.g. Sprite("atlas/titleScreen", "title/logo").</summary>
    public BitmapSource? Sprite(string atlas, string sprite)
    {
        var key = atlas + "|" + sprite;
        if (_imageCache.TryGetValue(key, out var cached))
            return cached;

        BitmapSource? result = null;
        try
        {
            var rects = Atlas(atlas);
            var sheet = Image(atlas + ".png");
            if (rects != null && sheet != null && rects.TryGetValue(sprite, out var r) &&
                r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 &&
                r.X + r.Width <= sheet.PixelWidth && r.Y + r.Height <= sheet.PixelHeight)
            {
                var crop = new CroppedBitmap(sheet, r);
                crop.Freeze();
                result = crop;
            }
        }
        catch
        {
            result = null;
        }

        _imageCache[key] = result;
        return result;
    }

    private Dictionary<string, Int32Rect>? Atlas(string atlas)
    {
        if (_atlasCache.TryGetValue(atlas, out var cached))
            return cached;

        Dictionary<string, Int32Rect>? rects = null;
        var bytes = ReadBytes(atlas + ".atlas");
        if (bytes != null)
        {
            try
            {
                rects = ParseAtlas(bytes);
            }
            catch
            {
                rects = null;
            }
        }

        if (rects != null)
            _atlasCache[atlas] = rects;
        return rects;
    }

    internal static Dictionary<string, Int32Rect> ParseAtlas(byte[] data)
    {
        var result = new Dictionary<string, Int32Rect>(StringComparer.Ordinal);
        using var br = new BinaryReader(new MemoryStream(data));
        if (Encoding.ASCII.GetString(br.ReadBytes(4)) != "BATL")
            throw new InvalidDataException("not a BATL atlas");

        br.ReadBytes(br.ReadByte()); // texture file name
        while (br.BaseStream.Position < br.BaseStream.Length)
        {
            var len = br.ReadByte();
            if (len == 0 || br.BaseStream.Position + len + 18 > br.BaseStream.Length)
                break;

            var name = Encoding.UTF8.GetString(br.ReadBytes(len));
            br.ReadUInt16(); // frame index
            int x = br.ReadUInt16(), y = br.ReadUInt16(), w = br.ReadUInt16(), h = br.ReadUInt16();
            br.ReadBytes(8); // offsets and original size
            result.TryAdd(name, new Int32Rect(x, y, w, h));
        }

        return result;
    }

    /// <summary>The game's own program icon, taken from deadcells.exe (or deadcells_gl.exe).</summary>
    public static ImageSource? GameIcon(string? gameRoot)
    {
        if (string.IsNullOrWhiteSpace(gameRoot))
            return null;

        foreach (var exe in new[] { "deadcells_gl.exe", "deadcells.launcher-backup.exe", "deadcells.exe" })
        {
            var path = Path.Combine(gameRoot, exe);
            if (!File.Exists(path))
                continue;

            var large = IntPtr.Zero;
            var small = IntPtr.Zero;
            try
            {
                if (ExtractIconEx(path, 0, out large, out small, 1) == 0 || large == IntPtr.Zero)
                    continue;

                var source = Imaging.CreateBitmapSourceFromHIcon(
                    large, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch
            {
            }
            finally
            {
                if (large != IntPtr.Zero) DestroyIcon(large);
                if (small != IntPtr.Zero) DestroyIcon(small);
            }
        }

        return null;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}

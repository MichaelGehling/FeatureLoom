using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FeatureLoom.Helpers;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Persisted name-to-id map of the payload types of a log (file <see cref="FileName"/> in the log folder).
/// Ids are assigned once per name and never reused, so stored entries keep their meaning even if
/// registration order changes or types are no longer registered.
/// <para>Binary layout (append-only): magic "FLTM" | u16 version | u16 reserved | per entry: u16 id, u16 name length, UTF-8 name, u32 CRC-32C over the entry.</para>
/// </summary>
public sealed class LogPayloadTypeMap
{
    /// <summary>File name of the map within the log folder.</summary>
    public const string FileName = "types.map";

    /// <summary>Current format version.</summary>
    /// <remarks>Version 2: append-only with a checksum per entry, so the file is never replaced while readers load it.</remarks>
    public const ushort CurrentVersion = 2;

    private static readonly byte[] Magic = { (byte)'F', (byte)'L', (byte)'T', (byte)'M' };

    private readonly Dictionary<string, ushort> idsByName = new Dictionary<string, ushort>(StringComparer.Ordinal);
    private readonly Dictionary<ushort, string> namesById = new Dictionary<ushort, string>();
    private int nextId;

    /// <summary>True if entries were added since creation, load or <see cref="ToBytes"/>/<see cref="Write"/>.</summary>
    public bool IsDirty { get; private set; }

    /// <summary>Number of entries.</summary>
    public int Count => idsByName.Count;

    /// <summary>All entries (name, id).</summary>
    public IEnumerable<KeyValuePair<string, ushort>> Entries => idsByName;

    /// <summary>Gets the id assigned to <paramref name="name"/>.</summary>
    public bool TryGetId(string name, out ushort id) => idsByName.TryGetValue(name, out id);

    /// <summary>Gets the name assigned to <paramref name="id"/>.</summary>
    public bool TryGetName(ushort id, out string name) => namesById.TryGetValue(id, out name);

    /// <summary>Assigns the next free id to a new <paramref name="name"/>. Returns false if no id up to <paramref name="maxId"/> is left.</summary>
    /// <exception cref="ArgumentException">The name is empty or already mapped.</exception>
    public bool TryAdd(string name, int maxId, out ushort id)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name must not be empty.", nameof(name));
        if (idsByName.ContainsKey(name)) throw new ArgumentException($"Name '{name}' is already mapped.", nameof(name));
        if (nextId > maxId || nextId > ushort.MaxValue)
        {
            id = 0;
            return false;
        }
        id = (ushort)nextId++;
        Add(name, id);
        IsDirty = true;
        return true;
    }

    private void Add(string name, ushort id)
    {
        idsByName.Add(name, id);
        namesById.Add(id, name);
        if (id >= nextId) nextId = id + 1;
    }

    private const int HeaderSize = 8;
    private const int EntryOverhead = 8;

    /// <summary>Serializes the map (header and all entries) and resets <see cref="IsDirty"/>.</summary>
    public byte[] ToBytes()
    {
        var bytes = Encode(true, new List<KeyValuePair<string, ushort>>(idsByName));
        IsDirty = false;
        return bytes;
    }

    private static byte[] Encode(bool withHeader, List<KeyValuePair<string, ushort>> entries)
    {
        var utf8 = Encoding.UTF8;
        int size = withHeader ? HeaderSize : 0;
        foreach (var pair in entries)
        {
            int length = utf8.GetByteCount(pair.Key);
            if (length > ushort.MaxValue) throw new InvalidOperationException($"Payload type name '{pair.Key}' is too long.");
            size += EntryOverhead + length;
        }

        var buffer = new byte[size];
        int pos = 0;
        if (withHeader)
        {
            // Bytes 6..7 are reserved (0).
            Array.Copy(Magic, buffer, Magic.Length);
            LittleEndian.WriteUInt16(buffer, Magic.Length, CurrentVersion);
            pos = HeaderSize;
        }
        foreach (var pair in entries)
        {
            int length = utf8.GetBytes(pair.Key, 0, pair.Key.Length, buffer, pos + 4);
            LittleEndian.WriteUInt16(buffer, pos, pair.Value);
            LittleEndian.WriteUInt16(buffer, pos + 2, (ushort)length);
            int end = pos + 4 + length;
            LittleEndian.WriteUInt32(buffer, end, Crc32C.Compute(buffer, pos, end - pos));
            pos = end + 4;
        }
        return buffer;
    }

    /// <summary>Parses a serialized map. Entries from the first incomplete or invalid one on (a torn append) are ignored.</summary>
    /// <exception cref="InvalidDataException">The header is missing, corrupt or of an unsupported version, or entries are duplicated.</exception>
    public static LogPayloadTypeMap Parse(byte[] data)
    {
        if (data == null) throw new ArgumentNullException(nameof(data));
        return Parse(data, out _);
    }

    /// <param name="data">Serialized map.</param>
    /// <param name="validLength">Length of the header and the valid entries; anything behind is a torn tail.</param>
    private static LogPayloadTypeMap Parse(byte[] data, out int validLength)
    {
        if (data.Length < HeaderSize) throw new InvalidDataException("Type map is truncated.");
        for (int i = 0; i < Magic.Length; i++)
        {
            if (data[i] != Magic[i]) throw new InvalidDataException("Not a type map.");
        }
        ushort version = LittleEndian.ReadUInt16(data, Magic.Length);
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported type map version {version}.");

        var map = new LogPayloadTypeMap();
        int pos = HeaderSize;
        while (pos + EntryOverhead <= data.Length)
        {
            int length = LittleEndian.ReadUInt16(data, pos + 2);
            int end = pos + 4 + length;
            if (end + 4 > data.Length || Crc32C.Compute(data, pos, end - pos) != LittleEndian.ReadUInt32(data, end)) break;
            ushort id = LittleEndian.ReadUInt16(data, pos);
            string name = Encoding.UTF8.GetString(data, pos + 4, length);
            if (map.idsByName.ContainsKey(name) || map.namesById.ContainsKey(id)) throw new InvalidDataException("Type map contains duplicate entries.");
            map.Add(name, id);
            pos = end + 4;
        }
        validLength = pos;
        return map;
    }

    /// <summary>Loads the map from <paramref name="directory"/>; returns an empty map if the file does not exist.</summary>
    public static LogPayloadTypeMap Load(string directory) => TryLoadExisting(directory, out var map, out _) ? map : new LogPayloadTypeMap();

    /// <summary>Loads the map from <paramref name="directory"/>; false if the file does not exist.</summary>
    /// <param name="directory">Log folder.</param>
    /// <param name="map">The loaded map.</param>
    /// <param name="validLength">
    /// Length of the valid part of the file. The file only grows, so a different file length means changed content
    /// (an appended entry, or completion of an entry that was torn while loading).
    /// </param>
    internal static bool TryLoadExisting(string directory, out LogPayloadTypeMap map, out long validLength)
    {
        byte[] data;
        try
        {
            // Read|Write|Delete sharing: the writer appends while readers (also of other processes) load the map.
            using (var stream = new FileStream(Path.Combine(directory, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
            {
                data = ReadAll(stream);
            }
        }
        catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
        {
            map = null;
            validLength = 0;
            return false;
        }
        map = Parse(data, out int length);
        validLength = length;
        return true;
    }

    private static byte[] ReadAll(FileStream stream)
    {
        // Reads up to the length seen when starting: an entry appended meanwhile is read with the next load.
        var data = new byte[stream.Length];
        int read = 0;
        while (read < data.Length)
        {
            int n = stream.Read(data, read, data.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read < data.Length) Array.Resize(ref data, read);
        return data;
    }

    /// <summary>Adds an entry of the persisted map unless its name or id is already mapped. Does not set <see cref="IsDirty"/>.</summary>
    internal bool TryImport(string name, ushort id)
    {
        if (idsByName.ContainsKey(name) || namesById.ContainsKey(id)) return false;
        Add(name, id);
        return true;
    }

    /// <summary>
    /// Adds all entries of the persisted map this map lacks, without setting <see cref="IsDirty"/>. If any entry contradicts this map,
    /// returns false and changes nothing.
    /// </summary>
    internal bool TryImportAll(LogPayloadTypeMap persisted)
    {
        foreach (var entry in persisted.idsByName)
        {
            bool compatible = idsByName.TryGetValue(entry.Key, out ushort id) ? id == entry.Value : !namesById.ContainsKey(entry.Value);
            if (!compatible) return false;
        }
        foreach (var entry in persisted.idsByName) TryImport(entry.Key, entry.Value);
        return true;
    }

    /// <summary>
    /// Persists the map to <paramref name="directory"/>: creates the file, or appends the entries it lacks.
    /// Must happen before the first entry with a newly assigned id is written.
    /// </summary>
    /// <remarks>
    /// The file is append-only, so readers (also of other processes) can load it at any time: it is never replaced or missing once
    /// created, and an entry being appended is ignored until it is complete. A new file is created via a temp file and rename, so it
    /// never appears without its header. A torn tail of an interrupted append is truncated before appending.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The file maps a name differently or contains names unknown to this map.</exception>
    public void Write(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            var data = ToBytes();
            try
            {
                AtomicFile.Write(path, data);
            }
            catch
            {
                // ToBytes reset it, but the entries are not persisted yet.
                IsDirty = true;
                throw;
            }
            return;
        }

        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            var persisted = Parse(ReadAll(stream), out int validLength);
            foreach (var pair in persisted.idsByName)
            {
                // Appending must never contradict the file: ids are only assigned by a map containing all persisted entries.
                if (!idsByName.TryGetValue(pair.Key, out ushort id) || id != pair.Value)
                    throw new InvalidOperationException($"'{path}' maps payload type '{pair.Key}' differently.");
            }
            var missing = new List<KeyValuePair<string, ushort>>();
            foreach (var pair in idsByName)
            {
                if (!persisted.idsByName.ContainsKey(pair.Key)) missing.Add(pair);
            }
            if (stream.Length > validLength) stream.SetLength(validLength);
            if (missing.Count > 0)
            {
                missing.Sort((a, b) => a.Value.CompareTo(b.Value));
                var bytes = Encode(false, missing);
                stream.Position = validLength;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }
        IsDirty = false;
    }
}

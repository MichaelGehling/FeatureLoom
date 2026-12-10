using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>
/// Lookup table file (<c>handles.tbl</c>) of a log: maps the source values of all <see cref="LogFieldKind.Handle"/> fields to handles.
/// Append-only; handles are never reused or changed.
/// </summary>
/// <remarks>
/// Header (little-endian): magic "FLHT" | u16 version | u16 reserved | 16 B log id | 16 B file id (new for every created file,
/// lets readers detect a recreated file) | u32 CRC-32 over the preceding bytes.
/// Entries: u32 entry length | u8 kind | u16 field slot | kind-specific data | u32 CRC-32C over the preceding bytes.
/// <list type="bullet">
/// <item>Kind 1 (field): UTF-8 field name. Slots are numbered in order of appearance. Tables are keyed by field name,
/// so they survive schema changes.</item>
/// <item>Kind 2 (value): u64 handle | UTF-8 source value. Per field, handles strictly increase in file order
/// (gaps are possible), and each value appears only once.</item>
/// </list>
/// Handle 0 stands for a null or empty source and is never stored. Loading stops at the first torn or invalid entry.
/// </remarks>
public static class LogHandleTableFile
{
    /// <summary>File name inside the log folder.</summary>
    public const string FileName = "handles.tbl";

    /// <summary>File magic "FLHT".</summary>
    public const uint Magic = 0x54484C46;

    /// <summary>Current format version.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>Size of the file header in bytes.</summary>
    public const int HeaderSize = 4 + 2 + 2 + 16 + 16 + 4;

    /// <summary>Entry kind of a field declaration.</summary>
    public const byte FieldEntryKind = 1;

    /// <summary>Entry kind of a value.</summary>
    public const byte ValueEntryKind = 2;

    private const int EntryPrefixSize = 4 + 1 + 2;
    private const int MinEntrySize = EntryPrefixSize + 1 + 4;
    // Bounds corrupt length prefixes.
    private const int MaxEntrySize = 64 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    /// <summary>Serializes a file header with a new random file id.</summary>
    public static byte[] CreateHeader(Guid logId)
    {
        var buffer = new byte[HeaderSize];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, Magic); pos += 4;
        LittleEndian.WriteUInt16(buffer, pos, CurrentVersion); pos += 2;
        pos += 2;
        Array.Copy(logId.ToByteArray(), 0, buffer, pos, 16); pos += 16;
        Array.Copy(Guid.NewGuid().ToByteArray(), 0, buffer, pos, 16); pos += 16;
        LittleEndian.WriteUInt32(buffer, pos, Crc32.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>Checks that <paramref name="buffer"/> starts with a valid header and returns its log id.</summary>
    public static bool TryParseHeader(byte[] buffer, int length, out Guid logId)
    {
        logId = default;
        if (buffer == null || length < HeaderSize) return false;
        if (LittleEndian.ReadUInt32(buffer, 0) != Magic || LittleEndian.ReadUInt16(buffer, 4) != CurrentVersion) return false;
        if (Crc32.Compute(buffer, 0, HeaderSize - 4) != LittleEndian.ReadUInt32(buffer, HeaderSize - 4)) return false;
        var idBytes = new byte[16];
        Array.Copy(buffer, 8, idBytes, 0, 16);
        logId = new Guid(idBytes);
        return true;
    }

    /// <summary>Encodes a field declaration entry.</summary>
    public static byte[] CreateFieldEntry(ushort slot, string fieldName)
    {
        if (string.IsNullOrEmpty(fieldName)) throw new ArgumentException("Field name must not be empty.", nameof(fieldName));
        return CreateEntry(FieldEntryKind, slot, 0, fieldName);
    }

    /// <summary>Encodes a value entry.</summary>
    public static byte[] CreateValueEntry(ushort slot, ulong handle, string value)
    {
        if (handle == 0) throw new ArgumentOutOfRangeException(nameof(handle), "Handle 0 is reserved for null or empty values.");
        if (string.IsNullOrEmpty(value)) throw new ArgumentException("Value must not be empty.", nameof(value));
        return CreateEntry(ValueEntryKind, slot, handle, value);
    }

    private static byte[] CreateEntry(byte kind, ushort slot, ulong handle, string text)
    {
        int textSize = Utf8.GetByteCount(text);
        int dataSize = kind == ValueEntryKind ? 8 : 0;
        long length = (long)EntryPrefixSize + dataSize + textSize + 4;
        if (length > MaxEntrySize) throw new ArgumentException("The value is too large for the lookup table.", nameof(text));
        var buffer = new byte[length];
        int pos = 0;
        LittleEndian.WriteUInt32(buffer, pos, (uint)length); pos += 4;
        buffer[pos++] = kind;
        LittleEndian.WriteUInt16(buffer, pos, slot); pos += 2;
        if (kind == ValueEntryKind)
        {
            LittleEndian.WriteUInt64(buffer, pos, handle);
            pos += 8;
        }
        pos += Utf8.GetBytes(text, 0, text.Length, buffer, pos);
        LittleEndian.WriteUInt32(buffer, pos, Crc32C.Compute(buffer, 0, pos));
        return buffer;
    }

    /// <summary>
    /// Returns the length of the entry at <paramref name="offset"/> if it is complete within <paramref name="available"/> bytes
    /// and its checksum is valid; otherwise 0 (torn or corrupt).
    /// </summary>
    public static int GetValidEntryLength(byte[] buffer, int offset, int available)
    {
        if (available < MinEntrySize) return 0;
        uint length = LittleEndian.ReadUInt32(buffer, offset);
        if (length < MinEntrySize || length > MaxEntrySize || length > available) return 0;
        int crcOffset = offset + (int)length - 4;
        return Crc32C.Compute(buffer, offset, (int)length - 4) == LittleEndian.ReadUInt32(buffer, crcOffset) ? (int)length : 0;
    }

    /// <summary>Decodes an entry validated by <see cref="GetValidEntryLength"/>. False if its structure is invalid.</summary>
    internal static bool TryDecodeEntry(byte[] buffer, int offset, int length, out byte kind, out ushort slot, out ulong handle, out string text)
    {
        kind = buffer[offset + 4];
        slot = LittleEndian.ReadUInt16(buffer, offset + 5);
        handle = 0;
        text = null;
        int pos = offset + EntryPrefixSize;
        int end = offset + length - 4;
        if (kind == ValueEntryKind)
        {
            if (end - pos < 9) return false;
            handle = LittleEndian.ReadUInt64(buffer, pos);
            pos += 8;
            if (handle == 0) return false;
        }
        else if (kind != FieldEntryKind) return false;
        if (end <= pos) return false;
        text = Utf8.GetString(buffer, pos, end - pos);
        return true;
    }
}

/// <summary>
/// In-memory content of a lookup table (see <see cref="LogHandleTableFile"/>). Not thread-safe, except for
/// <see cref="Field.GetSnapshot"/>, which may run concurrently with one thread adding values.
/// </summary>
internal sealed class LogHandleTable
{
    internal struct Entry
    {
        public string Value;
        public ulong Handle;
    }

    internal sealed class Field
    {
        private readonly Dictionary<string, ulong> handles = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private Entry[] entries = new Entry[8];
        private int count;

        public Field(string name, ushort slot)
        {
            Name = name;
            Slot = slot;
        }

        public string Name { get; }
        public ushort Slot { get; }

        /// <summary>Largest handle of the field (0 if it has no values).</summary>
        public ulong MaxHandle { get; private set; }

        public int Count => Volatile.Read(ref count);

        public bool TryGetHandle(string value, out ulong handle) => handles.TryGetValue(value, out handle);

        public bool Contains(string value) => handles.ContainsKey(value);

        /// <summary>False if the handle doesn't increase or the value is known already (invalid table entry).</summary>
        public bool TryAdd(string value, ulong handle)
        {
            if (handle <= MaxHandle || handles.ContainsKey(value)) return false;
            handles.Add(value, handle);
            if (count == entries.Length) Array.Resize(ref entries, count * 2);
            entries[count] = new Entry { Value = value, Handle = handle };
            // Publishes the entry for concurrent snapshots (the array is replaced before, never shrunk).
            Volatile.Write(ref count, count + 1);
            MaxHandle = handle;
            return true;
        }

        /// <summary>Entries in ascending handle order; only the first <paramref name="snapshotCount"/> are valid.</summary>
        public Entry[] GetSnapshot(out int snapshotCount)
        {
            snapshotCount = Volatile.Read(ref count);
            return Volatile.Read(ref entries);
        }
    }

    private readonly Dictionary<string, Field> fieldsByName = new Dictionary<string, Field>(StringComparer.Ordinal);
    private readonly List<Field> fieldsBySlot = new List<Field>();

    public int FieldCount => fieldsBySlot.Count;

    public Field GetField(string name) => fieldsByName.TryGetValue(name, out var field) ? field : null;

    /// <summary>Applies a decoded entry. False if it is invalid in the context of the table (loading must stop there).</summary>
    public bool TryApply(byte kind, ushort slot, ulong handle, string text)
    {
        if (kind == LogHandleTableFile.FieldEntryKind)
        {
            if (slot != fieldsBySlot.Count || fieldsByName.ContainsKey(text)) return false;
            AddField(text);
            return true;
        }
        if (slot >= fieldsBySlot.Count) return false;
        return fieldsBySlot[slot].TryAdd(text, handle);
    }

    /// <summary>Adds a field with the next slot.</summary>
    public Field AddField(string name)
    {
        if (fieldsBySlot.Count > ushort.MaxValue) throw new InvalidOperationException("The lookup table has too many fields.");
        var field = new Field(name, (ushort)fieldsBySlot.Count);
        fieldsByName.Add(name, field);
        fieldsBySlot.Add(field);
        return field;
    }

    /// <summary>
    /// Applies all valid entries of <paramref name="data"/> (starting at <paramref name="offset"/>, <paramref name="count"/> bytes)
    /// and returns the number of bytes consumed; stops at the first torn or invalid entry.
    /// </summary>
    public int Load(byte[] data, int offset, int count)
    {
        int pos = offset, end = offset + count;
        int entryLength;
        while ((entryLength = LogHandleTableFile.GetValidEntryLength(data, pos, end - pos)) > 0)
        {
            if (!LogHandleTableFile.TryDecodeEntry(data, pos, entryLength, out byte kind, out ushort slot, out ulong handle, out string text)) break;
            if (!TryApply(kind, slot, handle, text)) break;
            pos += entryLength;
        }
        return pos - offset;
    }
}

/// <summary>
/// Reader-side, incrementally loaded lookup table. Keeps the file open and reloads only appended entries. Thread-safe.
/// </summary>
internal sealed class LogHandleTableCache : IDisposable
{
    private readonly string path;
    private readonly MicroLock refreshLock = new MicroLock();
    private FileStream stream;
    private byte[] header;
    private long offset;
    private LogHandleTable table = new LogHandleTable();
    private bool disposed;

    public LogHandleTableCache(string path)
    {
        this.path = path;
    }

    /// <summary>Handle of <paramref name="value"/> in <paramref name="fieldName"/>. Unknown values trigger one refresh.</summary>
    public bool TryGetHandle(string fieldName, string value, out ulong handle)
    {
        using (refreshLock.Lock())
        {
            if (table.GetField(fieldName)?.TryGetHandle(value, out handle) == true) return true;
            Refresh();
            handle = 0;
            return table.GetField(fieldName)?.TryGetHandle(value, out handle) == true;
        }
    }

    /// <summary>Refreshes and returns the entries of <paramref name="fieldName"/> (ascending handles), or null if the field is unknown.</summary>
    public LogHandleTable.Entry[] GetEntries(string fieldName, out int count)
    {
        LogHandleTable.Field field;
        using (refreshLock.Lock())
        {
            Refresh();
            field = table.GetField(fieldName);
        }
        // Snapshot outside the lock: the caller evaluates its predicate without blocking other queries.
        count = 0;
        return field?.GetSnapshot(out count);
    }

    public void Dispose()
    {
        using (refreshLock.Lock())
        {
            disposed = true;
            Close();
        }
    }

    /// <summary>Loads entries appended since the last call. Never throws IO errors; a recreated file resets the table.</summary>
    private void Refresh()
    {
        if (disposed) throw new ObjectDisposedException(nameof(LogReader));
        try
        {
            if (stream == null)
            {
                if (!File.Exists(path)) return;
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            }
            long length = stream.Length;
            var headerBytes = new byte[LogHandleTableFile.HeaderSize];
            stream.Position = 0;
            if (length < headerBytes.Length || ReadAtMost(stream, headerBytes, headerBytes.Length) != headerBytes.Length ||
                !LogHandleTableFile.TryParseHeader(headerBytes, headerBytes.Length, out _))
            {
                Reset();
                return;
            }
            // A different header (new file id) means the file was recreated; a shorter file means it was rewritten.
            if (header == null || !AreEqual(header, headerBytes) || length < offset)
            {
                table = new LogHandleTable();
                header = headerBytes;
                offset = headerBytes.Length;
            }
            long available = length - offset;
            if (available <= 0 || available > int.MaxValue) return;
            var data = new byte[available];
            stream.Position = offset;
            int read = ReadAtMost(stream, data, data.Length);
            // Stops at a torn (concurrently written) entry; it is completed by a later refresh.
            offset += table.Load(data, 0, read);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            Close();
        }
    }

    private void Reset()
    {
        table = new LogHandleTable();
        header = null;
        offset = 0;
    }

    private void Close()
    {
        stream?.Dispose();
        stream = null;
        Reset();
    }

    private static bool AreEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static int ReadAtMost(Stream stream, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buffer, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }
}

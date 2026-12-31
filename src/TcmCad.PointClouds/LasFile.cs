// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using System.Buffers.Binary;
using System.Text;

namespace TcmCad.PointClouds;

/// <summary>
/// A LAS or LAZ file: the header and the points in file order. LAZ is read according to "LAZ Specification 1.4 R1" (see
/// LazCoder.cs), with items of version 2 (point formats 0–5) and 3 or 4 (point formats 6–10).
/// </summary>
/// <remarks>The file is read once, from the first point to the last. An instance is not safe for use from several threads.</remarks>
public sealed partial class LasFile : IDisposable
{
    private const string LazUser = "laszip encoded";
    private const ushort LazRecord = 22204;

    private readonly FileStream _file;
    private readonly long _length;
    private readonly LazFields _fields;
    private readonly LazBytes _bytes;
    private readonly LazStream _stream;
    private readonly PointItem[] _items = Array.Empty<PointItem>();
    private readonly LayeredItem[] _layered = Array.Empty<LayeredItem>();
    private readonly Layer[] _layers = Array.Empty<Layer>();
    private readonly byte[] _record;
    private readonly int _compressor;
    private readonly uint _chunkSize;
    private (long Points, long At)[]? _chunks; // chunk table; null = chunks are found one after another
    private long _read, _leftInChunk, _nextChunk;
    private int _chunk;

    /// <summary>The "lascompatible" record: formats 6–10 stored as 1–5, with the real class in the extra bytes (15.2).</summary>
    private readonly int _classAt = -1;

    /// <summary>The bytes of the file header.</summary>
    public byte[] Raw { get; }

    /// <summary>Point format 0–10.</summary>
    public int Format { get; }

    /// <summary>LAS version, for example "1.4".</summary>
    public string Version { get; }

    /// <summary>Bytes of one point record, with the extra bytes.</summary>
    public int RecordLength { get; }

    /// <summary>Number of points given in the header.</summary>
    public long Count { get; }

    /// <summary>Scale of the stored X, Y and Z.</summary>
    public double[] Scale { get; } = new double[3];

    /// <summary>Offset of the stored X, Y and Z.</summary>
    public double[] Offset { get; } = new double[3];

    /// <summary>Smallest X, Y and Z given in the header.</summary>
    public double[] Min { get; } = new double[3];

    /// <summary>Largest X, Y and Z given in the header.</summary>
    public double[] Max { get; } = new double[3];

    /// <summary>True for LAZ.</summary>
    public bool Compressed => _compressor != 0;

    private readonly long _points, _evlr;
    private readonly uint _evlrCount;
    private readonly List<(long At, int Length)> _vlrs = new(); // without the record about the compression

    /// <summary>Opens a file and reads its header.</summary>
    /// <param name="path">A .las or .laz file.</param>
    /// <param name="fields">Fields to unpack; it matters only for LAZ with point formats 6–10.</param>
    /// <exception cref="InvalidOperationException">The file is damaged or of a kind that is not supported.</exception>
    public LasFile(string path, LazFields fields = LazFields.All)
    {
        _fields = fields;
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
        _length = _file.Length;
        try
        {
            // ------------------------------------------------------------ header
            var h = new byte[375];
            var got = _file.ReadAtLeast(h, h.Length, throwOnEndOfStream: false);
            if (got < 227 || Encoding.ASCII.GetString(h, 0, 4) != "LASF")
            {
                throw new InvalidOperationException("The file is not a LAS/LAZ point cloud (no LASF signature).");
            }

            Version = $"{h[24]}.{h[25]}";
            int size = U16(h, 94);
            _points = U32(h, 96);
            var vlrCount = U32(h, 100);
            Format = h[104] & 0x3F;
            RecordLength = U16(h, 105);
            Count = U32(h, 107);
            if (size < 227 || size > _points || _points > _length)
            {
                throw new InvalidOperationException("LAS/LAZ: the header is damaged.");
            }

            for (var i = 0; i < 3; i++)
            {
                Scale[i] = F64(h, 131 + 8 * i);
                Offset[i] = F64(h, 155 + 8 * i);
                Max[i] = F64(h, 179 + 16 * i);
                Min[i] = F64(h, 187 + 16 * i);
            }

            if (h[24] == 1 && h[25] >= 4 && size >= 375 && got == 375)
            {
                (_evlr, _evlrCount) = ((long)U64(h, 235), U32(h, 243));
                Count = Count != 0 ? Count : (long)Math.Min(U64(h, 247), long.MaxValue);
            }

            Raw = new byte[size];
            _file.Position = 0;
            _file.ReadExactly(Raw);
            var basic = BaseLength(Format);
            if (RecordLength < basic)
            {
                throw new InvalidOperationException("LAS/LAZ: the point record is shorter than its format.");
            }

            // ------------------------------------------------------------ records after the header
            byte[]? laz = null, names = null;
            var compatible = false;
            long at = size;
            var head = new byte[54];
            for (uint i = 0; i < vlrCount && at + 54 <= _points; i++)
            {
                _file.Position = at;
                _file.ReadExactly(head);
                var user = Encoding.ASCII.GetString(head, 2, 16).TrimEnd('\0', ' ');
                int id = U16(head, 18), length = U16(head, 20);
                if (at + 54 + length > _points)
                {
                    break;
                }

                byte[] Data()
                {
                    var data = new byte[length];
                    _file.ReadExactly(data);
                    return data;
                }

                if (user == LazUser && id == LazRecord)
                {
                    laz = Data();
                }
                else
                {
                    compatible |= user == "lascompatible" && id == LazRecord;
                    names = user == "LASF_Spec" && id == 4 ? Data() : names;
                    _vlrs.Add((at, 54 + length));
                }

                at += 54 + length;
            }

            _record = new byte[RecordLength];
            _bytes = new LazBytes(_file);
            _stream = new LazStream(_bytes);
            _nextChunk = _points;
            _classAt = compatible ? ExtraAt(names, "classification", basic) : -1;
            if (laz is null)
            {
                if ((h[104] & 0xC0) != 0)
                {
                    throw new InvalidOperationException("LAZ: the record about the compression is missing.");
                }

                _bytes.Seek(_points);
                return;
            }

            // ------------------------------------------------------------ record about the compression (7)
            if (laz.Length < 34 || laz.Length < 34 + 6 * U16(laz, 32))
            {
                throw LazBytes.Damaged();
            }

            _compressor = U16(laz, 0);
            _chunkSize = U32(laz, 12);
            if (_compressor > 3 || U16(laz, 2) != 0)
            {
                throw new InvalidOperationException($"LAZ: this kind of compression is not supported ({_compressor}, {U16(laz, 2)}).");
            }

            if (_compressor == 0)
            {
                _bytes.Seek(_points);
                return;
            }

            var sum = 0;
            var items = new List<PointItem>();
            var layered = new List<LayeredItem>();
            for (var i = 0; i < U16(laz, 32); i++)
            {
                int type = U16(laz, 34 + 6 * i), length = U16(laz, 36 + 6 * i), version = U16(laz, 38 + 6 * i);
                if (type is 0 or 6 or 7 or 8 && version == 1)
                {
                    throw new InvalidOperationException("LAZ: the file was written by a very old program (compression version 1). Save it again as LAZ or LAS with a newer program.");
                }

                if (type is 9 ? version is not (1 or 2) : type >= 10 ? version is not (3 or 4) : version != 2)
                {
                    throw new InvalidOperationException($"LAZ: compression version {version} is not supported.");
                }

                PointItem? item = type switch
                {
                    0 => new ExtraItem(length),
                    6 => new Point10Item(),
                    7 => new TimeItem(),
                    8 => new ColorItem(),
                    9 => new WaveItem(),
                    _ => null,
                };
                LayeredItem? layer = type switch
                {
                    10 => new Point14Item { OwnPrevious = version == 4 },
                    11 => new ColorLayer(false) { OwnPrevious = version == 4 },
                    12 => new ColorLayer(true) { OwnPrevious = version == 4 },
                    13 => new WaveLayer { OwnPrevious = version == 4 },
                    14 => new ExtraLayers(length) { OwnPrevious = version == 4 },
                    _ => null,
                };
                if ((item?.Size ?? layer?.Size) != length || layer is null == (_compressor == 3) || layer is not null && (layer is Point14Item) != (i == 0) || item is not null && (item is Point10Item) != (i == 0))
                {
                    throw new InvalidOperationException("LAZ: the record about the compression is damaged.");
                }

                if (item is not null)
                {
                    items.Add(item);
                }
                else
                {
                    layered.Add(layer!);
                }

                sum += length;
            }

            if (sum != RecordLength)
            {
                throw new InvalidOperationException("LAZ: the record about the compression is damaged.");
            }

            _items = items.ToArray();
            _layered = layered.ToArray();
            _layers = layered.SelectMany(l => l.Layers).ToArray();
            if (_compressor > 1)
            {
                _chunks = ReadChunkTable();
                _nextChunk = _points + 8;
                if (_chunks is null && Adaptive && _compressor == 2)
                {
                    throw LazBytes.Damaged(); // without the table the number of points of a chunk is not known
                }
            }
        }
        catch (EndOfStreamException)
        {
            _file.Dispose();
            throw LazBytes.Damaged();
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    private bool Adaptive => _chunkSize is 0 or uint.MaxValue;

    private static ushort U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));

    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));

    private static double F64(byte[] b, int at) => BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(at));

    /// <summary>Length of a point record without extra bytes.</summary>
    private static int BaseLength(int format) => format switch
    {
        0 => 20, 1 => 28, 2 => 26, 3 => 34, 4 => 57, 5 => 63, 6 => 30, 7 => 36, 8 => 38, 9 => 59, 10 => 67,
        _ => throw new InvalidOperationException($"LAS/LAZ: point format {format} is not known."),
    };

    /// <summary>Place of the colour in a record; −1 = the format has no colour.</summary>
    public int ColorAt => Format switch { 2 => 20, 3 or 5 => 28, 7 or 8 or 10 => 30, _ => -1 };

    /// <summary>Class of a point: a whole byte in formats 6–10, the lower five bits in the older ones.</summary>
    public int ClassOf(byte[] record) => Format >= 6 ? record[16] : _classAt >= 0 && record[_classAt] != 0 ? record[_classAt] : record[15] & 31;

    /// <summary>Place of an extra byte by its name in the "Extra Bytes" record (LAS 1.4, 192 bytes per field).</summary>
    private int ExtraAt(byte[]? names, string name, int basic)
    {
        int[] sizes = { 0, 1, 1, 2, 2, 4, 4, 8, 8, 4, 8 };
        var at = basic;
        for (var i = 0; names is not null && i + 192 <= names.Length; i += 192)
        {
            int type = names[i + 2], size = type == 0 ? names[i + 3] : type <= 30 ? sizes[(type - 1) % 10 + 1] * ((type - 1) / 10 + 1) : 0;
            if (Encoding.ASCII.GetString(names, i + 4, 32).Contains(name, StringComparison.OrdinalIgnoreCase) && at < RecordLength)
            {
                return at;
            }

            at += size;
        }

        return -1;
    }

    // ------------------------------------------------------------------ chunks

    /// <summary>Number of points and place of every chunk (11.6); null = the table is missing or not valid.</summary>
    private (long, long)[]? ReadChunkTable()
    {
        try
        {
            var b = new byte[8];
            _file.Position = _points;
            _file.ReadExactly(b);
            var at = BinaryPrimitives.ReadInt64LittleEndian(b);
            if (at == -1)
            {
                _file.Position = _length - 8;
                _file.ReadExactly(b);
                at = BinaryPrimitives.ReadInt64LittleEndian(b);
            }

            if (at < _points + 8 || at > _length - 8)
            {
                return null;
            }

            _file.Position = at;
            _file.ReadExactly(b);
            var count = U32(b, 4);
            if (U32(b, 0) != 0 || count > (at - _points) / RecordLength)
            {
                return null; // every chunk has at least one point stored whole
            }

            var chunks = new (long, long)[count];
            if (count == 0)
            {
                return chunks;
            }

            var d = new LazStream(new LazBytes(_file));
            d.Start();
            var m = new IntegerModel(32, 2);
            int points = 0, bytes = 0;
            var position = _points + 8;
            for (var i = 0; i < count; i++)
            {
                if (Adaptive)
                {
                    points = m.Read(d, points, 0);
                }

                bytes = m.Read(d, bytes, 1);
                chunks[i] = (Adaptive ? (uint)points : _chunkSize, position);
                position += (uint)bytes;
            }

            return position == at ? chunks : null;
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Skips points of a plain LAS file (in LAZ every point has to be unpacked) and returns how many were skipped.</summary>
    public long Skip(long count)
    {
        count = _compressor == 0 ? Math.Min(count, Count - _read) : 0;
        if (count > 0)
        {
            _bytes.Skip(count * RecordLength);
            _read += count;
        }

        return count;
    }

    /// <summary>The next point as the bytes of its record (the same array in every call); null = the end.</summary>
    public byte[]? Next()
    {
        if (_read >= Count)
        {
            return null;
        }

        try
        {
            if (_compressor == 0)
            {
                // LAS: a file that is cut short ends at its last whole point
                if (_points + (_read + 1) * RecordLength > _length)
                {
                    return null;
                }

                _bytes.Read(_record);
            }
            else if (_leftInChunk == 0)
            {
                Begin();
            }
            else if (_compressor == 3)
            {
                var channel = 0;
                var at = 0;
                foreach (var item in _layered)
                {
                    channel = item.Read(_record.AsSpan(at, item.Size), channel);
                    at += item.Size;
                }

                _leftInChunk--;
            }
            else
            {
                var at = 0;
                foreach (var item in _items)
                {
                    item.Read(_stream, _record.AsSpan(at, item.Size));
                    at += item.Size;
                }

                _leftInChunk--;
            }
        }
        catch (EndOfStreamException)
        {
            throw LazBytes.Damaged();
        }

        _read++;
        return _record;
    }

    /// <summary>Start of a chunk: the first point is stored whole and the models start again (11.7).</summary>
    private void Begin()
    {
        var points = _compressor == 1 ? Count : Adaptive ? 0 : _chunkSize;
        if (_chunks is { } table)
        {
            if (_chunk >= table.Length)
            {
                throw LazBytes.Damaged();
            }

            (points, _nextChunk) = table[_chunk++];
        }

        if (_compressor != 3)
        {
            // without the table: a chunk starts exactly where the previous one ended
            if (_read == 0 || _chunks is not null)
            {
                _bytes.Seek(_nextChunk);
            }

            _bytes.Read(_record);
            var at = 0;
            foreach (var item in _items)
            {
                item.Reset(_record.AsSpan(at, item.Size));
                at += item.Size;
            }

            _leftInChunk = points - 1;
            if (_leftInChunk > 0 && _read + 1 < Count)
            {
                _stream.Start();
            }

            return;
        }

        // layers: the whole first point, the number of points, the sizes of the layers, then the layers
        var head = new byte[RecordLength + 4 + 4 * _layers.Length];
        _file.Position = _nextChunk;
        _file.ReadExactly(head);
        head.AsSpan(0, RecordLength).CopyTo(_record);
        points = U32(head, RecordLength);
        if (points == 0)
        {
            throw LazBytes.Damaged();
        }

        var from = _nextChunk + head.Length;
        for (var i = 0; i < _layers.Length; i++)
        {
            _layers[i].Size(U32(head, RecordLength + 4 + 4 * i), _length - from);
        }

        foreach (var layer in _layers)
        {
            from = layer.Load(_file, from, _fields);
        }

        _nextChunk = from;
        var channel = _record[15] >> 4 & 3;
        var p = 0;
        foreach (var item in _layered)
        {
            item.Reset(_record.AsSpan(p, item.Size), channel);
            p += item.Size;
        }

        _leftInChunk = points - 1;
    }

    /// <summary>Closes the file.</summary>
    public void Dispose() => _file.Dispose();

    // ------------------------------------------------------------------ LAZ → LAS

    /// <summary>Writes the same file without compression. The header and the other records stay. Returns the number of points.</summary>
    public static long Decompress(string lazPath, string lasPath)
    {
        using var laz = new LasFile(lazPath, LazFields.All);
        using var las = new FileStream(lasPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var h = (byte[])laz.Raw.Clone();
        var points = h.Length + laz._vlrs.Sum(v => (long)v.Length);
        var span = h.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[96..], (uint)points);
        BinaryPrimitives.WriteUInt32LittleEndian(span[100..], (uint)laz._vlrs.Count);
        h[104] = (byte)laz.Format;
        las.Write(h);
        foreach (var (at, length) in laz._vlrs)
        {
            laz.CopyTo(las, at, length);
        }

        long n = 0;
        while (laz.Next() is { } record)
        {
            las.Write(record);
            n++;
        }

        // records after the points (LAS 1.4) and waveforms (LAS 1.3) get a new place
        var shift = 0L;
        if (laz._evlrCount > 0 && laz._evlr >= laz._points && laz._evlr < laz._length)
        {
            shift = las.Position - laz._evlr;
            var end = laz.EvlrEnd();
            laz.CopyTo(las, laz._evlr, end - laz._evlr);
            BinaryPrimitives.WriteUInt64LittleEndian(span[235..], (ulong)(laz._evlr + shift));
        }

        if (h.Length >= 235 && h[25] >= 3 && U64(h, 227) is > 0 and var wave && (long)wave >= laz._points && (long)wave < laz._length)
        {
            if (shift == 0)
            {
                shift = las.Position - (long)wave;
                laz.CopyTo(las, (long)wave, laz._length - (long)wave);
            }

            BinaryPrimitives.WriteUInt64LittleEndian(span[227..], (ulong)((long)wave + shift));
        }

        if (laz.Compressed && n != laz.Count)
        {
            throw LazBytes.Damaged();
        }

        las.Position = 0;
        las.Write(h);
        return n;
    }

    /// <summary>End of the last record after the points (the chunk table can follow it).</summary>
    private long EvlrEnd()
    {
        var at = _evlr;
        var head = new byte[60];
        for (uint i = 0; i < _evlrCount && at + 60 <= _file.Length; i++)
        {
            _file.Position = at;
            _file.ReadExactly(head);
            var next = at + 60 + (long)Math.Min(U64(head, 20), long.MaxValue / 2);
            if (next > _length)
            {
                throw LazBytes.Damaged();
            }

            at = next;
        }

        return at;
    }

    private void CopyTo(Stream to, long from, long length)
    {
        var buffer = new byte[(int)Math.Min(length, 1 << 20)];
        _file.Position = from;
        while (length > 0)
        {
            var n = (int)Math.Min(length, buffer.Length);
            _file.ReadExactly(buffer, 0, n);
            to.Write(buffer, 0, n);
            length -= n;
        }
    }
}

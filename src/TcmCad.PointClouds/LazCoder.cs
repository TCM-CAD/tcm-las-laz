// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

namespace TcmCad.PointClouds;

// LAZ decoding, written from the public description of the format: "LAZ Specification 1.4", revision R1 (publisher: LAStools
// LiDAR Processing - rapidlasso GmbH; the same text is the OGC standard 24-070r1). Numbers in comments are its sections.

/// <summary>Frequencies of the symbols of one field (10.2). They divide the interval and change while reading.</summary>
internal sealed class SymbolModel
{
    private const int Precision = 15;

    private readonly ushort[] _count;
    private readonly uint[] _low; // lower limit of every symbol, 2^15 = 1; a sentinel at the end

    // for a quick search: the first symbol that can start in every part of the range
    private readonly ushort[]? _start;
    private readonly int _startShift;
    private int _total, _cycle, _left;

    public SymbolModel(int symbols)
    {
        _count = new ushort[symbols];
        _low = new uint[symbols + 1];
        _low[symbols] = 1u << Precision;
        if (symbols > 16)
        {
            var bits = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)symbols - 1);
            _startShift = Precision - bits;
            _start = new ushort[(1 << bits) + 1];
        }

        Reset();
    }

    public void Reset()
    {
        Array.Fill(_count, (ushort)1);
        _total = _count.Length;
        Spread();
        _left = _cycle = (_count.Length + 6) / 2;
    }

    /// <summary>New limits from the counts (10.2.3).</summary>
    private void Spread()
    {
        if (_total > 1 << Precision)
        {
            _total = 0;
            for (var i = 0; i < _count.Length; i++)
            {
                _total += _count[i] = (ushort)((_count[i] + 1) / 2);
            }
        }

        var scale = (1u << 31) / (uint)_total;
        uint sum = 0;
        for (var i = 0; i < _count.Length; i++)
        {
            _low[i] = (scale * sum) >> 16;
            sum += _count[i];
        }

        if (_start is not null)
        {
            var s = 0;
            for (var i = 0; i < _start.Length; i++)
            {
                var from = (uint)i << _startShift;
                while (s + 1 < _count.Length && _low[s + 1] <= from)
                {
                    s++;
                }

                _start[i] = (ushort)s;
            }
        }
    }

    /// <summary>The next symbol of the stream (10.2.4).</summary>
    public int Read(LazStream d)
    {
        var part = d.Length >> Precision;
        int s;
        if (_start is null)
        {
            s = 0;
            while (s + 1 < _count.Length && _low[s + 1] * part <= d.Value)
            {
                s++;
            }
        }
        else
        {
            var at = Math.Min(d.Value / part, (1u << Precision) - 1);
            var cell = at >> _startShift;
            int a = _start[cell], b = _start[cell + 1] + 1;
            while (b - a > 1)
            {
                var m = (a + b) / 2;
                if (_low[m] <= at)
                {
                    a = m;
                }
                else
                {
                    b = m;
                }
            }

            s = a;
        }

        var low = _low[s] * part;
        d.Narrow(low, (s + 1 < _count.Length ? _low[s + 1] * part : d.Length) - low);
        _count[s]++;
        _total++;
        if (--_left == 0)
        {
            Spread();
            _left = _cycle = Math.Min(_cycle * 5 / 4, 8 * (_count.Length + 6));
        }

        return s;
    }
}

/// <summary>Frequency of one bit (10.3): other precision and thresholds than for symbols.</summary>
internal sealed class BitModel
{
    private const int Precision = 13;

    private int _zeros, _total, _cycle, _left;
    private uint _split;

    public BitModel() => Reset();

    public void Reset() => (_zeros, _total, _split, _cycle, _left) = (1, 2, 1u << (Precision - 1), 4, 4);

    public int Read(LazStream d)
    {
        var low = _split * (d.Length >> Precision);
        int bit;
        if (d.Value < low)
        {
            bit = 0;
            _zeros++;
            d.Narrow(0, low);
        }
        else
        {
            bit = 1;
            d.Narrow(low, d.Length - low);
        }

        if (--_left == 0)
        {
            _total += _cycle;
            if (_total > 1 << Precision)
            {
                _total = (_total + 1) / 2;
                _zeros = (_zeros + 1) / 2;
                if (_zeros == _total)
                {
                    _total++;
                }
            }

            _split = ((1u << 31) / (uint)_total * (uint)_zeros) >> (31 - Precision);
            _left = _cycle = Math.Min(_cycle * 5 / 4, 64);
        }

        return bit;
    }
}

/// <summary>
/// One compressed stream (9): <see cref="Value"/> is the position in the current interval of length <see cref="Length"/>. When the
/// interval gets narrow, the next byte is added.
/// </summary>
internal sealed class LazStream
{
    private readonly LazBytes _bytes;

    public uint Value { get; private set; }

    public uint Length { get; private set; }

    public LazStream(LazBytes bytes) => _bytes = bytes;

    /// <summary>Start of a new stream: the first four bytes (9.3.1).</summary>
    public void Start()
    {
        Value = 0;
        for (var i = 0; i < 4; i++)
        {
            Value = Value << 8 | _bytes.Next();
        }

        Length = uint.MaxValue;
    }

    /// <summary>The chosen part of the interval: from <paramref name="low"/>, of length <paramref name="length"/>; reads on if needed (9.4.1).</summary>
    public void Narrow(uint low, uint length)
    {
        if (length == 0)
        {
            throw LazBytes.Damaged();
        }

        var value = Value - low;
        while (length < 1u << 24)
        {
            value = value << 8 | _bytes.Next();
            length <<= 8;
        }

        (Value, Length) = (value, length);
    }

    /// <summary>Bits stored without compression (10.4.2); above 19 bits the lowest 16 come first.</summary>
    public uint Bits(int count)
    {
        if (count > 19)
        {
            var low = Bits(16);
            return Bits(count - 16) << 16 | low;
        }

        var part = Length >> count;
        var raw = Value / part;
        if (raw >> count != 0)
        {
            throw LazBytes.Damaged();
        }

        Narrow(raw * part, part);
        return raw;
    }

    public ulong Bits64()
    {
        // 64 bits: 16 + 16 + 16 + 16, the lowest first
        ulong v = 0;
        for (var i = 0; i < 64; i += 16)
        {
            v |= (ulong)Bits(16) << i;
        }

        return v;
    }
}

/// <summary>Bytes of one stream, in order: from memory (a layer) or from the file.</summary>
internal sealed class LazBytes
{
    private readonly Stream? _file;
    private byte[] _data;
    private int _at, _end;

    public LazBytes(Stream file)
    {
        _file = file;
        _data = new byte[1 << 16];
    }

    public LazBytes(byte[] data, int length)
    {
        _data = data;
        _end = length;
    }

    /// <summary>New content of the same stream in memory.</summary>
    public void Reset(byte[] data, int length) => (_data, _at, _end) = (data, 0, length);

    /// <summary>Reading goes on from another place in the file.</summary>
    public void Seek(long position)
    {
        _file!.Position = position;
        _at = _end = 0;
    }

    public uint Next()
    {
        if (_at == _end)
        {
            Fill();
        }

        return _data[_at++];
    }

    public void Read(Span<byte> to)
    {
        while (to.Length > 0)
        {
            if (_at == _end)
            {
                Fill();
            }

            var n = Math.Min(to.Length, _end - _at);
            _data.AsSpan(_at, n).CopyTo(to);
            _at += n;
            to = to[n..];
        }
    }

    /// <summary>Skips bytes of the file without reading them.</summary>
    public void Skip(long count)
    {
        if (count <= _end - _at)
        {
            _at += (int)count;
        }
        else
        {
            Seek(_file!.Position + count - (_end - _at));
        }
    }

    private void Fill()
    {
        _at = 0;
        _end = _file?.Read(_data, 0, _data.Length) ?? 0;
        if (_end == 0)
        {
            throw Damaged();
        }
    }

    public static InvalidOperationException Damaged() => new("LAZ: the file is damaged or incomplete.");
}

/// <summary>
/// Differences of integers (10.5): first the number of bits k, then up to 8 highest bits as a symbol, and the rest without
/// compression. The models of the bits are shared by all contexts of a field; the model of k is separate for each.
/// </summary>
internal sealed class IntegerModel
{
    private readonly int _width;
    private readonly SymbolModel[] _k;
    private readonly BitModel _one = new();
    private readonly SymbolModel?[] _high;

    /// <summary>Number of bits of the last difference; other fields use it as a context.</summary>
    public int K { get; private set; }

    public IntegerModel(int width, int contexts)
    {
        _width = width;
        _k = new SymbolModel[contexts];
        for (var i = 0; i < contexts; i++)
        {
            _k[i] = new SymbolModel(width + 1);
        }

        _high = new SymbolModel?[width + 1];
    }

    public void Reset()
    {
        K = 0;
        foreach (var m in _k)
        {
            m.Reset();
        }

        _one.Reset();
        foreach (var m in _high)
        {
            m?.Reset();
        }
    }

    /// <summary>Value = predicted + difference, in the range of the field (10.5.4).</summary>
    public int Read(LazStream d, int predicted, int context = 0)
    {
        var v = unchecked(predicted + Difference(d, context));
        return _width == 32 ? v : v & ((1 << _width) - 1);
    }

    private int Difference(LazStream d, int context)
    {
        var k = K = _k[context].Read(d);
        if (k == 0)
        {
            return _one.Read(d);
        }

        if (k == 32)
        {
            return int.MinValue;
        }

        var c = (uint)(_high[k] ??= new SymbolModel(1 << Math.Min(k, 8))).Read(d);
        if (k > 8)
        {
            c = c << (k - 8) | d.Bits(k - 8);
        }

        return c >= 1u << (k - 1) ? (int)c + 1 : (int)c - ((1 << k) - 1);
    }
}

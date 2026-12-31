// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using System.Buffers.Binary;

namespace TcmCad.PointClouds;

/// <summary>Models of one field by context; created when they are first needed.</summary>
internal sealed class SymbolSet
{
    private readonly SymbolModel?[] _models;
    private readonly int _symbols;

    public SymbolSet(int symbols, int contexts)
    {
        _symbols = symbols;
        _models = new SymbolModel?[contexts];
    }

    public int Read(LazStream d, int context = 0) => (_models[context] ??= new SymbolModel(_symbols)).Read(d);

    public void Reset()
    {
        foreach (var m in _models)
        {
            m?.Reset();
        }
    }
}

/// <summary>Running median of five values (13.1, figure 24).</summary>
internal sealed class RunningMedian
{
    private readonly int[] _v = new int[5]; // sorted
    private bool _dropLargest = true;

    public int Value => _v[2];

    public void Reset()
    {
        Array.Clear(_v);
        _dropLargest = true;
    }

    public void Add(int x)
    {
        var median = _v[2];
        var drop = _dropLargest;
        int i;
        if (drop)
        {
            for (i = 4; i > 0 && _v[i - 1] > x; i--)
            {
                _v[i] = _v[i - 1];
            }
        }
        else
        {
            for (i = 0; i < 4 && _v[i + 1] < x; i++)
            {
                _v[i] = _v[i + 1];
            }
        }

        _v[i] = x;
        _dropLargest = x < median || x == median && !drop;
    }
}

/// <summary>
/// GPS time (13.2, 14.1) as a 64-bit integer, with up to four sequences of times and the step of each.
/// </summary>
internal sealed class TimeModel
{
    private readonly bool _layered;
    private readonly int _same, _full; // special values of the "case" field when there is a step
    private readonly SymbolModel _case, _caseZero;
    private readonly IntegerModel _low = new(32, 9);
    private readonly long[] _time = new long[4];
    private readonly int[] _delta = new int[4], _counter = new int[4];
    private int _frame, _newest;

    /// <param name="layered">The form for point formats 6–10 (Point14), where "no change" is not among the values.</param>
    public TimeModel(bool layered)
    {
        _layered = layered;
        (_same, _full) = layered ? (-1, 511) : (511, 512);
        _case = new SymbolModel(layered ? 515 : 516);
        _caseZero = new SymbolModel(layered ? 5 : 6);
    }

    public long Time => _time[_frame];

    public void Reset(long first)
    {
        _case.Reset();
        _caseZero.Reset();
        _low.Reset();
        Array.Clear(_time);
        Array.Clear(_delta);
        Array.Clear(_counter);
        (_time[0], _frame, _newest) = (first, 0, 0);
    }

    public long Read(LazStream d)
    {
        while (true)
        {
            var delta = _delta[_frame];
            int c;
            if (delta == 0)
            {
                // the shorter list: [no change], a step, the whole time, other sequences
                c = _caseZero.Read(d) + (_layered ? 1 : 0);
                if (c == 0)
                {
                    return Time;
                }

                if (c == 1)
                {
                    var first = _low.Read(d, 0, 0);
                    (_delta[_frame], _counter[_frame]) = (first, 0);
                    return Step(first);
                }

                c += _full - 2;
            }
            else
            {
                c = _case.Read(d);
            }

            if (c == _same)
            {
                return Time;
            }

            if (c == _full)
            {
                var high = _low.Read(d, (int)(Time >> 32), 8);
                var time = (long)high << 32 | d.Bits(32);
                _frame = _newest = (_newest + 1) & 3;
                (_time[_frame], _delta[_frame], _counter[_frame]) = (time, 0, 0);
                return time;
            }

            if (c > _full)
            {
                _frame = (_frame + c - _full) & 3; // another sequence, then again
                continue;
            }

            switch (c)
            {
                case 0:
                    return Step(Learn(_low.Read(d, 0, 7)));
                case 1:
                    _counter[_frame] = 0;
                    return Step(_low.Read(d, delta, 1));
                case < 500:
                    return Step(_low.Read(d, unchecked(c * delta), c < 10 ? 2 : 3));
                case 500:
                    return Step(Learn(_low.Read(d, unchecked(500 * delta), 4)));
                case < 510:
                    return Step(_low.Read(d, unchecked(-(c - 500) * delta), 5));
                default:
                    return Step(Learn(_low.Read(d, unchecked(-10 * delta), 6)));
            }
        }
    }

    private long Step(int by) => _time[_frame] = unchecked(_time[_frame] + by);

    /// <summary>A step that was not a small multiple four times in a row becomes the new step of the sequence.</summary>
    private int Learn(int step)
    {
        if (++_counter[_frame] > 3)
        {
            (_delta[_frame], _counter[_frame]) = (step, 0);
        }

        return step;
    }
}

/// <summary>Colours (13.3, 14.2): low and high byte separately, green from the change of red, blue from the mean change of both.</summary>
internal sealed class ColorModel
{
    private readonly SymbolModel _changed = new(128);
    private readonly SymbolModel[] _diff = Enumerable.Range(0, 6).Select(_ => new SymbolModel(256)).ToArray();

    public void Reset()
    {
        _changed.Reset();
        foreach (var m in _diff)
        {
            m.Reset();
        }
    }

    /// <summary>Bytes of R G B (2 each, low first): the previous point on input, the new one on output.</summary>
    public void Read(LazStream d, Span<byte> c)
    {
        var changed = _changed.Read(d);
        Span<byte> old = stackalloc byte[6];
        c[..6].CopyTo(old);
        for (var part = 0; part < 2; part++)
        {
            if ((changed & 1 << part) != 0)
            {
                c[part] = (byte)(old[part] + _diff[part].Read(d));
            }
        }

        if ((changed & 64) == 0)
        {
            c[..2].CopyTo(c[2..]);
            c[..2].CopyTo(c[4..]);
            return;
        }

        // the stream holds the low bytes of green and blue, then the high ones
        for (var part = 0; part < 2; part++)
        {
            var red = c[part] - old[part];
            Next(d, c, old, changed, 2 + part, red);
            Next(d, c, old, changed, 4 + part, (red + c[2 + part] - old[2 + part]) / 2);
        }
    }

    private void Next(LazStream d, Span<byte> c, ReadOnlySpan<byte> old, int changed, int at, int shift)
    {
        if ((changed & 1 << at) != 0)
        {
            c[at] = (byte)(Math.Clamp(old[at] + shift, 0, 255) + _diff[at].Read(d));
        }
    }
}

/// <summary>Waveform packet (13.5, 14.4), 29 bytes.</summary>
internal sealed class WaveModel
{
    private readonly SymbolModel _index = new(256);
    private readonly SymbolSet _kind = new(4, 4);
    private readonly IntegerModel _offset = new(32, 1), _size = new(32, 1), _point = new(32, 1), _xyz = new(32, 3);
    private int _lastKind, _lastDiff;

    public void Reset()
    {
        _index.Reset();
        _kind.Reset();
        _offset.Reset();
        _size.Reset();
        _point.Reset();
        _xyz.Reset();
        (_lastKind, _lastDiff) = (0, 0);
    }

    public void Read(LazStream d, Span<byte> w)
    {
        w[0] = (byte)_index.Read(d);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(w[1..]);
        var size = BinaryPrimitives.ReadInt32LittleEndian(w[9..]);
        _lastKind = _kind.Read(d, _lastKind);
        offset = _lastKind switch
        {
            0 => offset,
            1 => unchecked(offset + (uint)size),
            2 => unchecked(offset + (ulong)(long)(_lastDiff = _offset.Read(d, _lastDiff))),
            _ => d.Bits64(),
        };
        BinaryPrimitives.WriteUInt64LittleEndian(w[1..], offset);
        BinaryPrimitives.WriteInt32LittleEndian(w[9..], _size.Read(d, size));
        Next(d, w[13..], _point, 0);
        for (var i = 0; i < 3; i++)
        {
            Next(d, w[(17 + 4 * i)..], _xyz, i);
        }
    }

    private static void Next(LazStream d, Span<byte> at, IntegerModel m, int context) =>
        BinaryPrimitives.WriteInt32LittleEndian(at, m.Read(d, BinaryPrimitives.ReadInt32LittleEndian(at), context));
}

/// <summary>A part of a point record of formats 0–5: the bytes of the previous point on input, of the new one on output.</summary>
internal abstract class PointItem
{
    public abstract int Size { get; }

    /// <summary>Start of a chunk: the first point is stored without compression.</summary>
    public abstract void Reset(ReadOnlySpan<byte> first);

    public abstract void Read(LazStream d, Span<byte> item);
}

/// <summary>Basic fields of formats 0–5 (13.1).</summary>
internal sealed class Point10Item : PointItem
{
    // index of the pair "number of returns, return number" (figure 23)
    private static readonly byte[] ReturnMap =
    {
        15, 14, 13, 12, 11, 10, 9, 8,
        14, 0, 1, 3, 6, 10, 10, 9,
        13, 1, 2, 4, 7, 11, 11, 10,
        12, 3, 4, 5, 8, 12, 12, 11,
        11, 6, 7, 8, 9, 13, 13, 12,
        10, 10, 11, 12, 13, 14, 14, 13,
        9, 10, 11, 12, 13, 14, 15, 14,
        8, 9, 10, 11, 12, 13, 14, 15,
    };

    private readonly SymbolModel _changed = new(64);
    private readonly SymbolSet _bits = new(256, 256), _class = new(256, 256), _angle = new(256, 2), _user = new(256, 256);
    private readonly IntegerModel _intensity = new(16, 4), _source = new(16, 1), _dx = new(32, 2), _dy = new(32, 22), _z = new(32, 20);
    private readonly RunningMedian[] _medianX = Medians(), _medianY = Medians();
    private readonly ushort[] _lastIntensity = new ushort[16];
    private readonly int[] _lastZ = new int[8];

    private static RunningMedian[] Medians() => Enumerable.Range(0, 16).Select(_ => new RunningMedian()).ToArray();

    public override int Size => 20;

    public override void Reset(ReadOnlySpan<byte> first)
    {
        _changed.Reset();
        foreach (var s in new[] { _bits, _class, _angle, _user })
        {
            s.Reset();
        }

        foreach (var m in new[] { _intensity, _source, _dx, _dy, _z })
        {
            m.Reset();
        }

        for (var i = 0; i < 16; i++)
        {
            _medianX[i].Reset();
            _medianY[i].Reset();
        }

        Array.Clear(_lastIntensity);
        Array.Clear(_lastZ);
    }

    public override void Read(LazStream d, Span<byte> p)
    {
        var changed = _changed.Read(d);
        if ((changed & 32) != 0)
        {
            p[14] = (byte)_bits.Read(d, p[14]);
        }

        int r = p[14] & 7, n = p[14] >> 3 & 7;
        var m = ReturnMap[n * 8 + r];
        var level = Math.Abs(n - r);
        if ((changed & 16) != 0)
        {
            _lastIntensity[m] = (ushort)_intensity.Read(d, _lastIntensity[m], Math.Min((int)m, 3));
        }

        BinaryPrimitives.WriteUInt16LittleEndian(p[12..], _lastIntensity[m]);
        if ((changed & 8) != 0)
        {
            p[15] = (byte)_class.Read(d, p[15]);
        }

        if ((changed & 4) != 0)
        {
            p[16] = (byte)(p[16] + _angle.Read(d, p[14] >> 6 & 1));
        }

        if ((changed & 2) != 0)
        {
            p[17] = (byte)_user.Read(d, p[17]);
        }

        if ((changed & 1) != 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(p[18..], (ushort)_source.Read(d, BinaryPrimitives.ReadUInt16LittleEndian(p[18..])));
        }

        var single = n == 1 ? 1 : 0;
        var dx = _dx.Read(d, _medianX[m].Value, single);
        _medianX[m].Add(dx);
        Move(p, dx);
        var dy = _dy.Read(d, _medianY[m].Value, (Math.Min(_dx.K, 20) & ~1) + single);
        _medianY[m].Add(dy);
        Move(p[4..], dy);
        _lastZ[level] = _z.Read(d, _lastZ[level], (Math.Min((_dx.K + _dy.K) / 2, 18) & ~1) + single);
        BinaryPrimitives.WriteInt32LittleEndian(p[8..], _lastZ[level]);
    }

    private static void Move(Span<byte> at, int by) => BinaryPrimitives.WriteInt32LittleEndian(at, unchecked(BinaryPrimitives.ReadInt32LittleEndian(at) + by));
}

internal sealed class TimeItem : PointItem
{
    private readonly TimeModel _time = new(layered: false);

    public override int Size => 8;

    public override void Reset(ReadOnlySpan<byte> first) => _time.Reset(BinaryPrimitives.ReadInt64LittleEndian(first));

    public override void Read(LazStream d, Span<byte> item) => BinaryPrimitives.WriteInt64LittleEndian(item, _time.Read(d));
}

internal sealed class ColorItem : PointItem
{
    private readonly ColorModel _color = new();

    public override int Size => 6;

    public override void Reset(ReadOnlySpan<byte> first) => _color.Reset();

    public override void Read(LazStream d, Span<byte> item) => _color.Read(d, item);
}

internal sealed class WaveItem : PointItem
{
    private readonly WaveModel _wave = new();

    public override int Size => 29;

    public override void Reset(ReadOnlySpan<byte> first) => _wave.Reset();

    public override void Read(LazStream d, Span<byte> item) => _wave.Read(d, item);
}

/// <summary>Extra bytes after the point (13.4): each on its own, as the difference from the previous point.</summary>
internal sealed class ExtraItem : PointItem
{
    private readonly SymbolSet _diff;

    public ExtraItem(int size)
    {
        Size = size;
        _diff = new SymbolSet(256, size);
    }

    public override int Size { get; }

    public override void Reset(ReadOnlySpan<byte> first) => _diff.Reset();

    public override void Read(LazStream d, Span<byte> item)
    {
        for (var i = 0; i < Size; i++)
        {
            item[i] = (byte)(item[i] + _diff.Read(d, i));
        }
    }
}

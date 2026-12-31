// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using System.Buffers.Binary;

namespace TcmCad.PointClouds;

/// <summary>Which fields of a point are unpacked; the layers of the others are skipped (11.7).</summary>
[Flags]
public enum LazFields
{
    /// <summary>Coordinates, intensity, class and colour: enough to show a point cloud, and faster.</summary>
    Shown = 1,

    /// <summary>All fields.</summary>
    All = 3,
}

/// <summary>One layer: a compressed stream of its own. An empty layer = the fields are the same as in the first point of the chunk (11.7).</summary>
internal sealed class Layer
{
    private readonly bool _shown;
    private byte[] _data = Array.Empty<byte>();
    private readonly LazBytes _bytes = new(Array.Empty<byte>(), 0);
    private int _length;

    public LazStream Stream { get; }

    /// <summary>The layer exists and is read.</summary>
    public bool On { get; private set; }

    public Layer(bool shown)
    {
        _shown = shown;
        Stream = new LazStream(_bytes);
    }

    public void Size(uint length, long left) => _length = length <= left && length <= int.MaxValue ? (int)length : throw LazBytes.Damaged();

    public long Load(Stream file, long at, LazFields fields)
    {
        On = _length > 0 && (_shown || fields == LazFields.All);
        if (On)
        {
            if (_data.Length < _length)
            {
                _data = new byte[Math.Max(_length, 1 << 12)];
            }

            file.Position = at;
            file.ReadExactly(_data, 0, _length);
            _bytes.Reset(_data, _length);
            Stream.Start();
        }

        return at + _length;
    }
}

/// <summary>A part of a point record of formats 6–10. Each of the four scanner channels has its own models and previous point (12.2).</summary>
internal abstract class LayeredItem
{
    public abstract int Size { get; }

    public abstract IReadOnlyList<Layer> Layers { get; }

    /// <summary>Version 4 of the item: every channel has its own previous point, as intended.</summary>
    public bool OwnPrevious { get; init; }

    public abstract void Reset(ReadOnlySpan<byte> first, int channel);

    /// <summary>Reads the next point and returns its scanner channel (given to the other parts).</summary>
    public abstract int Read(Span<byte> item, int channel);
}

/// <summary>Basic fields of formats 6–10 (14.1) in nine layers.</summary>
internal sealed class Point14Item : LayeredItem
{
    private const int Z = 8, Intensity = 12, Returns = 14, Flags = 15, Class = 16, User = 17, Angle = 18, Source = 20, Time = 22;

    // row = number of returns, column = return number (figure 26)
    private static readonly string[] ReturnMap =
    {
        "0123453445555555", "1013333333333333", "2124444444433333", "3345444444444444",
        "4344544444444444", "5344454444444444", "3344445444444444", "4344444544444444",
        "4344444454444444", "5344444445444444", "5344444444544444", "5334444444455444",
        "5334444444455544", "5334444444445554", "5334444444444555", "5334444444444455",
    };

    private sealed class Context
    {
        public bool Used;
        public readonly byte[] Last = new byte[30];
        public readonly SymbolSet Changed = new(128, 8), Number = new(16, 16), Return = new(16, 16), Class = new(256, 64), Flags = new(64, 64), User = new(256, 64);
        public readonly SymbolModel Channel = new(3), SameTimeReturn = new(13);
        public readonly IntegerModel Dx = new(32, 2), Dy = new(32, 22), Z = new(32, 20), Intensity = new(16, 4), Angle = new(16, 2), Source = new(16, 1);
        public readonly RunningMedian[] MedianX = Enumerable.Range(0, 12).Select(_ => new RunningMedian()).ToArray(), MedianY = Enumerable.Range(0, 12).Select(_ => new RunningMedian()).ToArray();
        public readonly int[] LastZ = new int[8];
        public readonly ushort[] LastIntensity = new ushort[8];
        public readonly TimeModel Time = new(layered: true);

        public void Reset(ReadOnlySpan<byte> first)
        {
            Used = true;
            first.CopyTo(Last);
            foreach (var s in new[] { Changed, Number, Return, Class, Flags, User })
            {
                s.Reset();
            }

            Channel.Reset();
            SameTimeReturn.Reset();
            foreach (var m in new[] { Dx, Dy, Z, Intensity, Angle, Source })
            {
                m.Reset();
            }

            for (var i = 0; i < 12; i++)
            {
                MedianX[i].Reset();
                MedianY[i].Reset();
            }

            Array.Fill(LastZ, BinaryPrimitives.ReadInt32LittleEndian(first[Point14Item.Z..]));
            Array.Fill(LastIntensity, BinaryPrimitives.ReadUInt16LittleEndian(first[Point14Item.Intensity..]));
            Time.Reset(BinaryPrimitives.ReadInt64LittleEndian(first[Point14Item.Time..]));
        }
    }

    private readonly Layer _xy = new(true), _z = new(true), _class = new(true), _flags = new(false), _intensity = new(true),
        _angle = new(false), _user = new(false), _source = new(false), _time = new(false);
    private readonly Context?[] _contexts = new Context?[4];
    private int _channel, _kind; // kind of return of the previous point and whether the time changed

    public Point14Item() => Layers = new[] { _xy, _z, _class, _flags, _intensity, _angle, _user, _source, _time };

    public override int Size => 30;

    public override IReadOnlyList<Layer> Layers { get; }

    public override void Reset(ReadOnlySpan<byte> first, int channel)
    {
        foreach (var c in _contexts)
        {
            if (c is not null)
            {
                c.Used = false;
            }
        }

        _channel = channel;
        (_contexts[channel] ??= new Context()).Reset(first);
        _kind = 2 * Kind(first[Returns] & 15, first[Returns] >> 4);
    }

    /// <summary>3 = single, 2 = first, 1 = last, 0 = middle return.</summary>
    private static int Kind(int number, int count) => number == 1 ? count < 2 ? 3 : 2 : number >= count ? 1 : 0;

    public override int Read(Span<byte> item, int channel)
    {
        var before = _channel;
        var from = _contexts[_channel]!;
        var d = _xy.Stream;
        var changed = from.Changed.Read(d, _kind);
        if ((changed & 64) != 0)
        {
            _channel = (_channel + from.Channel.Read(d) + 1) & 3;
            var to = _contexts[_channel] ??= new Context();
            if (!to.Used)
            {
                to.Reset(from.Last);
            }
        }

        var c = _contexts[_channel]!;
        var p = c.Last.AsSpan();
        int r = p[Returns] & 15, n = p[Returns] >> 4;
        if ((changed & 4) != 0)
        {
            n = c.Number.Read(d, n);
        }

        var timeChanged = changed >> 4 & 1;
        r = (changed & 3) switch
        {
            0 => r,
            1 => (r + 1) & 15,
            2 => (r + 15) & 15,
            _ => timeChanged != 0 ? c.Return.Read(d, r) : (r + c.SameTimeReturn.Read(d) + 2) & 15,
        };
        p[Returns] = (byte)(n << 4 | r);
        var single = n == 1 ? 1 : 0;
        var kind = Kind(r, n);
        _kind = 2 * kind + timeChanged;

        // position
        var m = 2 * (ReturnMap[n][r] - '0') + timeChanged;
        var dx = c.Dx.Read(d, c.MedianX[m].Value, single);
        c.MedianX[m].Add(dx);
        Move(p, dx);
        var dy = c.Dy.Read(d, c.MedianY[m].Value, (Math.Min(c.Dx.K, 20) & ~1) + single);
        c.MedianY[m].Add(dy);
        Move(p[4..], dy);
        if (_z.On)
        {
            ref var z = ref c.LastZ[Math.Min(Math.Abs(n - r), 7)];
            z = c.Z.Read(_z.Stream, z, (Math.Min((c.Dx.K + c.Dy.K) / 2, 18) & ~1) + single);
            BinaryPrimitives.WriteInt32LittleEndian(p[Z..], z);
        }

        // the other fields, each from its own layer
        if (_class.On)
        {
            p[Class] = (byte)c.Class.Read(_class.Stream, (p[Class] & 31) * 2 + (kind == 3 ? 1 : 0));
        }

        var flags = p[Flags] & 15 | p[Flags] >> 2 & 48; // without the scanner channel
        if (_flags.On)
        {
            flags = c.Flags.Read(_flags.Stream, flags);
        }

        p[Flags] = (byte)(flags & 15 | _channel << 4 | (flags & 48) << 2);
        if (_intensity.On)
        {
            ref var i = ref c.LastIntensity[_kind];
            i = (ushort)c.Intensity.Read(_intensity.Stream, i, kind);
            BinaryPrimitives.WriteUInt16LittleEndian(p[Intensity..], i);
        }

        if (_angle.On && (changed & 8) != 0)
        {
            Next(_angle.Stream, p[Angle..], c.Angle, timeChanged);
        }

        if (_user.On)
        {
            p[User] = (byte)c.User.Read(_user.Stream, p[User] >> 2);
        }

        if (_source.On && (changed & 32) != 0)
        {
            Next(_source.Stream, p[Source..], c.Source, 0);
        }

        if (_time.On && timeChanged != 0)
        {
            BinaryPrimitives.WriteInt64LittleEndian(p[Time..], c.Time.Read(_time.Stream));
        }

        p.CopyTo(item);
        // In version 3 the other items are told the channel only when it has changed, and 0 otherwise.
        // The specification does not say this; it was measured on files of all formats with several channels.
        return OwnPrevious || _channel != before ? _channel : 0;
    }

    private static void Move(Span<byte> at, int by) => BinaryPrimitives.WriteInt32LittleEndian(at, unchecked(BinaryPrimitives.ReadInt32LittleEndian(at) + by));

    private static void Next(LazStream d, Span<byte> at, IntegerModel m, int context) =>
        BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)m.Read(d, BinaryPrimitives.ReadUInt16LittleEndian(at), context));
}

/// <summary>
/// Further fields of formats 6–10 (colour, infrared, waveform, extra bytes). After a change of channel the previous point is not
/// always the one of the new channel: if that channel was already used, the previous point of the old channel is taken and
/// changed, with the models of the new one (12.2).
/// </summary>
internal abstract class LayeredExtra<T> : LayeredItem where T : class
{
    private readonly T?[] _models = new T?[4];
    private readonly byte[]?[] _last = new byte[]?[4];
    private readonly bool[] _used = new bool[4];
    private int _channel;

    protected abstract T Create();

    protected abstract void Reset(T model);

    protected abstract void Read(T model, Span<byte> item);

    public override void Reset(ReadOnlySpan<byte> first, int channel)
    {
        Array.Clear(_used);
        _channel = channel;
        Begin(channel, first);
    }

    private void Begin(int channel, ReadOnlySpan<byte> first)
    {
        _used[channel] = true;
        first.CopyTo(_last[channel] ??= new byte[Size]);
        Reset(_models[channel] ??= Create());
    }

    public override int Read(Span<byte> item, int channel)
    {
        var last = _last[channel];
        if (channel != _channel)
        {
            if (_used[channel])
            {
                last = _last[OwnPrevious ? channel : _channel];
            }
            else
            {
                Begin(channel, _last[_channel]);
                last = _last[channel];
            }

            _channel = channel;
        }

        Read(_models[channel]!, last);
        last.CopyTo(item);
        return channel;
    }
}

internal sealed class ColorLayer : LayeredExtra<ColorLayer.Models>
{
    internal sealed class Models
    {
        public readonly ColorModel Color = new();
        public readonly SymbolModel Changed = new(4), Low = new(256), High = new(256);
    }

    private readonly bool _nir;
    private readonly Layer _color = new(true), _infrared = new(false);

    public ColorLayer(bool nir)
    {
        _nir = nir;
        Layers = nir ? new[] { _color, _infrared } : new[] { _color };
    }

    public override int Size => _nir ? 8 : 6;

    public override IReadOnlyList<Layer> Layers { get; }

    protected override Models Create() => new();

    protected override void Reset(Models m)
    {
        m.Color.Reset();
        m.Changed.Reset();
        m.Low.Reset();
        m.High.Reset();
    }

    protected override void Read(Models m, Span<byte> c)
    {
        if (_color.On)
        {
            m.Color.Read(_color.Stream, c);
        }

        if (_infrared.On)
        {
            var d = _infrared.Stream;
            var changed = m.Changed.Read(d);
            if ((changed & 1) != 0)
            {
                c[6] = (byte)(c[6] + m.Low.Read(d));
            }

            if ((changed & 2) != 0)
            {
                c[7] = (byte)(c[7] + m.High.Read(d));
            }
        }
    }
}

internal sealed class WaveLayer : LayeredExtra<WaveModel>
{
    private readonly Layer _wave = new(false);

    public WaveLayer() => Layers = new[] { _wave };

    public override int Size => 29;

    public override IReadOnlyList<Layer> Layers { get; }

    protected override WaveModel Create() => new();

    protected override void Reset(WaveModel m) => m.Reset();

    protected override void Read(WaveModel m, Span<byte> item)
    {
        if (_wave.On)
        {
            m.Read(_wave.Stream, item);
        }
    }
}

/// <summary>Extra bytes: every byte has a layer of its own.</summary>
internal sealed class ExtraLayers : LayeredExtra<SymbolSet>
{
    private readonly Layer[] _layers;

    public ExtraLayers(int size)
    {
        Size = size;
        _layers = Enumerable.Range(0, size).Select(_ => new Layer(false)).ToArray();
    }

    public override int Size { get; }

    public override IReadOnlyList<Layer> Layers => _layers;

    protected override SymbolSet Create() => new(256, Size);

    protected override void Reset(SymbolSet m) => m.Reset();

    protected override void Read(SymbolSet m, Span<byte> item)
    {
        for (var i = 0; i < _layers.Length; i++)
        {
            if (_layers[i].On)
            {
                item[i] = (byte)(item[i] + m.Read(_layers[i].Stream, i));
            }
        }
    }
}

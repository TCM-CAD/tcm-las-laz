# TCM LAS / LAZ

Reader of LAS and LAZ point clouds in plain C#. No dependencies and no native libraries.

It is a part of [TCM CAD](https://www.tcmroads.com), published so that others can use it, read it and improve it.
[Na srpskom](README.sr.md)

- LAS and LAZ, all point formats 0–10, extra bytes and waveform packets.
- LAZ with chunks of a fixed or variable size, or as one stream, with or without a chunk table.
- Points are read one after another, so the size of the file does not matter for memory.
- Unpacks LAZ into LAS.
- Damaged files are refused with a message.

## Use

```csharp
using TcmCad.PointClouds;

using var file = new LasFile("terrain.laz");
Console.WriteLine($"{file.Count} points, format {file.Format}");

foreach (var p in file.Points())
    if (p.Classification == 2)
        Console.WriteLine($"{p.X} {p.Y} {p.Z}");

LasFile.Decompress("terrain.laz", "terrain.las");
```

- `Points()` gives coordinates, intensity, class, returns, GPS time and colour.
- `Next()` gives the raw bytes of every record, for all other fields.
- `new LasFile(path, LazFields.Shown)` unpacks only coordinates, intensity, class and colour. That is faster for LAZ with
  point formats 6–10.
- A damaged or unsupported file gives an `InvalidOperationException`.

Try it from the command line:

```
dotnet run -c Release --project samples/LasInfo -- terrain.laz
```

## Build and test

You need the .NET 10 SDK.

```
dotnet run -c Release --project tests/TcmCad.PointClouds.Tests
```

## Not included

- Writing of LAZ.
- LAZ written by very old programs (compression version 1). Save such a file again with a newer program.
- Coordinate systems: the records are kept when unpacking, but not interpreted.

## Sources

The decoder was written from "LAZ Specification 1.4", revision R1, published by LAStools LiDAR Processing - rapidlasso GmbH, the
same text as the [OGC standard 24-070r1](https://docs.ogc.org/cs/24-070r1/24-070r1.pdf). No code of other libraries was used.
This project is not connected with the publisher and is not endorsed by them.

## Contributing

Reports and changes are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). Files that cannot be opened are the most useful
reports. Please send only files that you are allowed to share, best cut down to a few points.

## License

[Mozilla Public License 2.0](LICENSE). You may use the library in any program, commercial and closed ones too. If you change
these files and distribute the result, the changed files have to stay available under the same license.

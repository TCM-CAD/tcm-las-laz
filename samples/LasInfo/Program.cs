// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using TcmCad.PointClouds;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Usage: LasInfo <file.las|file.laz> [unpacked.las]");
    return 1;
}

try
{
    if (args.Length == 2)
    {
        Console.WriteLine($"{LasFile.Decompress(args[0], args[1])} points written to {args[1]}");
        return 0;
    }

    using var file = new LasFile(args[0], LazFields.Shown);
    Console.WriteLine($"{(file.Compressed ? "LAZ" : "LAS")} {file.Version}, point format {file.Format}, {file.Count} points");
    Console.WriteLine($"X {file.Min[0]:0.000} to {file.Max[0]:0.000}, Y {file.Min[1]:0.000} to {file.Max[1]:0.000}, Z {file.Min[2]:0.000} to {file.Max[2]:0.000}");
    foreach (var group in file.Points().GroupBy(p => p.Classification).OrderBy(g => g.Key))
    {
        Console.WriteLine($"class {group.Key,3}: {group.LongCount()} points, mean height {group.Average(p => p.Z):0.000}");
    }

    return 0;
}
catch (Exception e) when (e is InvalidOperationException or IOException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using System.Diagnostics;
using System.Security.Cryptography;
using TcmCad.PointClouds;
using static Check;

// Small LAZ files of all point formats, written by independent programs, and SHA-256 of their original (uncompressed) points.
var samples = new (string File, string Hash)[]
{
    ("format-00", "92AA024015D99E1B82B703A80B8BF53E93C9C7E6AB89BA53652D4CAD616BD64C"),
    ("format-01", "51B10C7CAEB2D7261865B8C998831D6D6AC7D47FAC7D2F319260F9BFCF35B73C"),
    ("format-02", "A83B30D95059EB34E6D34FB00987273C936616264B818101C418BAF6931E30CF"),
    ("format-03", "6000FFCEF8465D6C1E245398D270C0194D8A0D10C41659690B4A8030AF2ABEBC"),
    ("format-04", "50A75679DDFB3A02B4E60264440618C71BB037A8EEF273C1DEBB712B456F92A4"),
    ("format-05", "EBA19ABE9E18D32596806ADD7DD231B68C4ABBE2E0209837F84F0F966DBA4238"),
    ("format-06", "B4F49DFE3353D27D5228C20D9F2F519F1457BFEE870F617A79B80CC60E7FAFE4"),
    ("format-07", "DF4CF0D3610B35990B84D94B34472DA7AC812ECC91D575B798BC06B05B569CD5"),
    ("format-08", "DD40D9019ACB77A91F65AFB69A4BF6D3795F1961422FFDC3BAA48832F4FC2F2C"),
    ("format-09", "047C31D1ECEEEC81264D5FDFB91036BD6BCA02681F4ACB72048AD52E785A3E0C"),
    ("format-10", "EB988449086A691E50A7EEA5438647E4C9846DFC9B3B87AEDAB29896DA0CD4FC"),
    ("chunks-of-different-size", "8C9A66EBD56C55E6C7107CB69749F4B60DCC87F0DD7E3AFF62F59993444D5597"),
    ("one-stream", "8C9A66EBD56C55E6C7107CB69749F4B60DCC87F0DD7E3AFF62F59993444D5597"),
    ("no-chunk-table", "A01C240FB34C2C897953F08FED16B6F72F17AC324B1A4D46F78EE6D9E7BDFB01"),
    ("item-version-4", "33A9C65CA9913384FF959A2E1FF78E56C94A8676C54F08FDE1B644D217AD2B9F"),
};
string Data(string name) => Path.Combine(AppContext.BaseDirectory, "data", name + ".laz");
var temp = Directory.CreateTempSubdirectory("tcm-las-laz").FullName;

foreach (var (file, hash) in samples)
{
    Test($"{file}: the same points as the original, byte for byte", () =>
    {
        var las = Path.Combine(temp, file + ".las");
        long count;
        using (var laz = new LasFile(Data(file)))
        {
            count = laz.Count;
            True(laz.Compressed && count > 0);
        }

        True(LasFile.Decompress(Data(file), las) == count, "number of points");
        var b = File.ReadAllBytes(las);
        var points = b.AsSpan(BitConverter.ToInt32(b, 96), (int)count * BitConverter.ToUInt16(b, 105));
        True(Convert.ToHexString(SHA256.HashData(points)) == hash, "points differ");
        using var a = new LasFile(Data(file));
        using var c = new LasFile(las);
        True(!c.Compressed && a.Points().SequenceEqual(c.Points()), "LAZ and LAS must give the same points");
    });
}

Test("coordinates, intensity and class", () =>
{
    using var laz = new LasFile(Data("cloud"));
    True(laz.Count == 1000 && laz.Format is >= 0 and <= 10 && laz.Version.StartsWith("1."), $"{laz.Count} {laz.Format} {laz.Version}");
    var all = laz.Points().ToList();
    True(all.Count == 1000, "number of points");
    var p = all[123];
    True(Math.Abs(p.X - 7398012.3) < 1e-6 && Math.Abs(p.Z - 112.3) < 1e-6 && p.Classification == 6 && p.Intensity == 123, p.ToString());
    for (var i = 0; i < 3; i++)
    {
        var axis = i;
        var values = all.Select(q => axis == 0 ? q.X : axis == 1 ? q.Y : q.Z).ToList();
        True(Math.Abs(values.Min() - laz.Min[i]) < 1e-6 && Math.Abs(values.Max() - laz.Max[i]) < 1e-6, "limits of the header, axis " + i);
    }
});

Test("only the fields for display: the same coordinates, intensity, class and colour", () =>
{
    foreach (var (file, _) in samples)
    {
        using var all = new LasFile(Data(file));
        using var shown = new LasFile(Data(file), LazFields.Shown);
        True(all.Points().Select(p => (p.X, p.Y, p.Z, p.Intensity, p.Classification, p.Color))
            .SequenceEqual(shown.Points().Select(p => (p.X, p.Y, p.Z, p.Intensity, p.Classification, p.Color))), file);
    }
});

Test("Skip in a plain LAS file", () =>
{
    var las = Path.Combine(temp, "skip.las");
    LasFile.Decompress(Data("cloud"), las);
    using var whole = new LasFile(las);
    using var part = new LasFile(las);
    var want = whole.Points().Skip(700).First();
    True(part.Skip(700) == 700 && part.PointOf(part.Next()!) == want);
    True(part.Skip(10000) == 299 && part.Next() is null, "to the end");
});

Test("damaged files give a message, without a crash or a standstill", () =>
{
    var path = Path.Combine(temp, "damaged.laz");
    var random = new Random(5);
    var refused = 0;
    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 2000; i++)
    {
        var b = File.ReadAllBytes(Data(samples[i % samples.Length].File));
        if (i % 4 == 0)
        {
            Array.Resize(ref b, random.Next(b.Length));
        }
        else
        {
            for (var k = 0; k < 4; k++)
            {
                b[random.Next(i % 4 == 1 ? 400 : b.Length)] = (byte)random.Next(256);
            }
        }

        File.WriteAllBytes(path, b);
        try
        {
            using var file = new LasFile(path);
            _ = file.Points().Take(100000).Count();
        }
        catch (InvalidOperationException)
        {
            refused++;
        }
    }

    True(refused > 300 && watch.Elapsed.TotalSeconds < 120, $"refused {refused}, {watch.Elapsed.TotalSeconds:0} s");
});

Test("a file that is not a point cloud", () =>
{
    var path = Path.Combine(temp, "text.las");
    File.WriteAllText(path, new string('x', 1000));
    True(Throws<InvalidOperationException>(() => new LasFile(path).Dispose()));
    True(Throws<FileNotFoundException>(() => new LasFile(Path.Combine(temp, "missing.las")).Dispose()));
});

Directory.Delete(temp, true);
return Report();

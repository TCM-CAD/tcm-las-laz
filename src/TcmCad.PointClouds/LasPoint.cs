// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

using System.Buffers.Binary;

namespace TcmCad.PointClouds;

/// <summary>The usual fields of one point, already in real coordinates.</summary>
/// <param name="X">X coordinate.</param>
/// <param name="Y">Y coordinate.</param>
/// <param name="Z">Height.</param>
/// <param name="Intensity">Strength of the return, 0–65535.</param>
/// <param name="Classification">Class of the point, for example 2 = ground.</param>
/// <param name="ReturnNumber">Which return of the pulse this is, from 1.</param>
/// <param name="ReturnCount">Number of returns of the pulse.</param>
/// <param name="GpsTime">GPS time as stored in the file; null = the point format has none.</param>
/// <param name="Color">Red, green and blue as stored, 0–65535 in most files; null = the point format has none.</param>
public readonly record struct LasPoint(
    double X, double Y, double Z, ushort Intensity, byte Classification, byte ReturnNumber, byte ReturnCount,
    double? GpsTime, (ushort R, ushort G, ushort B)? Color);

public sealed partial class LasFile
{
    /// <summary>
    /// The remaining points, one after another. Fields that were left out when the file was opened (<see cref="LazFields"/>) keep the
    /// value of the first point of their chunk.
    /// </summary>
    public IEnumerable<LasPoint> Points()
    {
        while (Next() is { } record)
        {
            yield return PointOf(record);
        }
    }

    /// <summary>The usual fields of a record returned by <see cref="Next"/>.</summary>
    public LasPoint PointOf(byte[] record)
    {
        ArgumentNullException.ThrowIfNull(record);
        double At(int axis) => BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(4 * axis)) * Scale[axis] + Offset[axis];
        ushort Word(int at) => BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(at));
        var modern = Format >= 6;
        int returns = record[14];
        var time = modern ? 22 : Format is 1 or 3 or 4 or 5 ? 20 : -1;
        var color = ColorAt;
        return new LasPoint(
            At(0), At(1), At(2), Word(12), (byte)ClassOf(record),
            (byte)(modern ? returns & 15 : returns & 7), (byte)(modern ? returns >> 4 : returns >> 3 & 7),
            time < 0 ? null : BinaryPrimitives.ReadDoubleLittleEndian(record.AsSpan(time)),
            color < 0 ? null : (Word(color), Word(color + 2), Word(color + 4)));
    }
}

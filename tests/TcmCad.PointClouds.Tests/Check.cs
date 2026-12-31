// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Copyright (c) 2026 TCM Roads Team

/// <summary>A very small test runner, so that the tests need no packages.</summary>
internal static class Check
{
    private static int _run, _failed;

    public static void Test(string name, Action body)
    {
        _run++;
        try
        {
            body();
            Console.WriteLine("  ok    " + name);
        }
        catch (Exception e)
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name}: {e.GetType().Name}: {e.Message}");
        }
    }

    public static void True(bool condition, string message = "condition is false")
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static bool Throws<T>(Action body) where T : Exception
    {
        try
        {
            body();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    /// <summary>Exit code: 0 = everything passed.</summary>
    public static int Report()
    {
        Console.WriteLine(_failed == 0 ? $"All {_run} tests passed." : $"{_failed} of {_run} tests failed.");
        return _failed == 0 ? 0 : 1;
    }
}

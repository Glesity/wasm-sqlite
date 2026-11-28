using System.Diagnostics;

namespace Glesity.Wasm.Sqlite.WasiTests;

public sealed class TestRunner
{
    private readonly List<(string Name, Action Body)> _tests = [];
    private int _passed;
    private int _failed;

    public void Test(string name, Action body) => _tests.Add((name, body));

    public int RunAll()
    {
        Console.WriteLine($"Running {_tests.Count} comprehensive WASI SQLite tests...");
        var totalSw = Stopwatch.StartNew();

        foreach (var (name, body) in _tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                body();
                sw.Stop();
                _passed++;
                Console.WriteLine($"  [PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                _failed++;
                Console.Error.WriteLine($"  [FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex}");
            }
        }

        totalSw.Stop();
        Console.WriteLine($"Result: {_passed} passed, {_failed} failed in {totalSw.ElapsedMilliseconds} ms.");
        return _failed == 0 ? 0 : 1;
    }
}

public static class Assert
{
    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception(message ?? $"Expected <{expected}>, but got <{actual}>.");
    }

    public static void SequenceEqual<T>(ReadOnlySpan<T> expected, ReadOnlySpan<T> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new Exception($"Sequences differ (expected length {expected.Length}, actual {actual.Length}).");
    }

    public static void True(bool condition, string message = "Expected condition to be true.")
    {
        if (!condition) throw new Exception(message);
    }

    public static void Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"Expected exception of type {typeof(TException).Name}, but none was thrown.");
    }
}
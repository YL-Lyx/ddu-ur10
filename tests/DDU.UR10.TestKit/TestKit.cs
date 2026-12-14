using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace DDU.UR10.TestKit;

/// <summary>Marks a public static or instance method without parameters as a test.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute { }

public sealed class AssertionException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool condition, string message = "expected true")
    {
        if (!condition) throw new AssertionException(message);
    }

    public static void False(bool condition, string message = "expected false") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string? what = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{what ?? "value"}: expected {Format(expected)}, got {Format(actual)}");
    }

    public static void Near(double expected, double actual, double tolerance, string? what = null)
    {
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
            throw new AssertionException(
                $"{what ?? "value"}: expected {Format(expected)} ± {Format(tolerance)}, got {Format(actual)}");
    }

    public static TException Throws<TException>(Action action, string? what = null) where TException : Exception
    {
        try { action(); }
        catch (TException e) { return e; }
        catch (Exception e) { throw new AssertionException($"{what ?? "call"}: expected {typeof(TException).Name}, got {e.GetType().Name}"); }
        throw new AssertionException($"{what ?? "call"}: expected {typeof(TException).Name}, nothing was thrown");
    }

    static string Format<T>(T value) => value switch
    {
        null => "null",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}

public static class TestRunner
{
    /// <summary>Runs every [Test] method in the assembly. Optional args filter by substring of "Class.Method".
    /// Returns the process exit code: 0 when all passed.</summary>
    public static int Run(Assembly assembly, string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var tests = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<TestAttribute>() is not null)
                .Select(m => (Type: t, Method: m, Name: $"{t.Name}.{m.Name}")))
            .Where(x => args.Length == 0 || args.Any(a => x.Name.Contains(a, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToList();

        int failed = 0;
        var total = Stopwatch.StartNew();
        foreach (var (type, method, name) in tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                object? target = method.IsStatic ? null : Activator.CreateInstance(type);
                var result = method.Invoke(target, null);
                if (result is Task task) task.GetAwaiter().GetResult();
                Console.WriteLine($"  pass  {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception e)
            {
                failed++;
                var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
                Console.WriteLine($"  FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
                if (inner is not AssertionException) Console.WriteLine(inner.StackTrace);
            }
        }

        Console.WriteLine($"{tests.Count - failed} passed, {failed} failed, {tests.Count} total ({total.ElapsedMilliseconds} ms)");
        return failed == 0 && tests.Count > 0 ? 0 : 1;
    }
}

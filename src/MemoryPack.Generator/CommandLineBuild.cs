using System.Reflection;
using System.Runtime.ExceptionServices;

namespace MemoryPack.Generator;

// A compiler started from the command line generates for every type once, so it does them on every core.
// An editor generates again for the types that changed, and is better off going through them one by one.
internal static class CommandLineBuild
{
    public static bool IsActive { get; } = Assembly.GetEntryAssembly()?.GetName().Name is "csc" or "VBCSCompiler";

    /// <summary>The results come back in the order of the items. Of several failures, the first item's is thrown.</summary>
    public static TResult[] Map<T, TResult>(IReadOnlyList<T> items, Func<T, TResult> map, CancellationToken token)
    {
        var results = new TResult[items.Count];
        var failures = new ExceptionDispatchInfo?[items.Count];

        Parallel.For(0, items.Count, new ParallelOptions { CancellationToken = token }, i =>
        {
            try
            {
                results[i] = map(items[i]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures[i] = ExceptionDispatchInfo.Capture(ex);
            }
        });

        foreach (var failure in failures) failure?.Throw();
        return results;
    }
}

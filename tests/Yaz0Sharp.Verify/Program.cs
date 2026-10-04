using System.Collections.Concurrent;
using System.Diagnostics;
using Yaz0Sharp;

// Decompresses every Yaz0 file in a romfs dump, recompresses it, and checks the round trip comes
// back identical, comparing the compressed size against what the game shipped.
//
// usage: Yaz0Sharp.Verify <romfs> [level]

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Yaz0Sharp.Verify <romfs> [level]");
    return 2;
}

int level = args.Length > 1 ? int.Parse(args[1]) : Yaz0.DefaultLevel;
ConcurrentBag<string> failures = [];
int total = 0, alignmentKept = 0;
long shipped = 0, ours = 0, raw = 0;
Stopwatch clock = Stopwatch.StartNew();

Parallel.ForEach(Directory.EnumerateFiles(args[0], "*", SearchOption.AllDirectories), path =>
{
    byte[] data = File.ReadAllBytes(path);
    if (!Yaz0.IsCompressed(data)) return;
    string name = Path.GetRelativePath(args[0], path);

    try
    {
        byte[] plain = Yaz0.Decompress(data);
        byte[] packed = Yaz0.Compress(plain, Yaz0.GetAlignment(data), level);

        if (!Yaz0.Decompress(packed).AsSpan().SequenceEqual(plain))
            failures.Add($"{name}: round trip differs");
        if (Yaz0.GetAlignment(packed) == Yaz0.GetAlignment(data))
            Interlocked.Increment(ref alignmentKept);

        Interlocked.Increment(ref total);
        Interlocked.Add(ref shipped, data.Length);
        Interlocked.Add(ref ours, packed.Length);
        Interlocked.Add(ref raw, plain.Length);
    }
    catch (Exception e)
    {
        failures.Add($"{name}: {e.Message}");
    }
});

Console.WriteLine($"{total - failures.Count}/{total} Yaz0 files round trip (level {level}, {clock.Elapsed.TotalSeconds:F1}s)");
Console.WriteLine($"{alignmentKept}/{total} keep their alignment field");
Console.WriteLine($"raw {raw:N0}  shipped {shipped:N0}  ours {ours:N0} ({100.0 * ours / shipped:F2}% of shipped)");
foreach (string f in failures.OrderBy(f => f).Take(25)) Console.WriteLine("  " + f);
return failures.IsEmpty ? 0 : 1;

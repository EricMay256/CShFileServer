using System.Collections.Immutable;

namespace TestProject.FileSystem;

/// <summary>
/// Windows device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9). Windows opens the device instead of a file for these,
/// in any case and with any extension ("con.txt" is still CON), so they are refused on every OS: a tree browsed on
/// Linux today may be copied to Windows tomorrow. One list, shared by <see cref="PathGuard"/> and <see cref="SafeFileName"/>.
/// </summary>
public static class ReservedDeviceNames
{
    private static readonly ImmutableHashSet<string> Names = ImmutableHashSet.CreateRange(
        StringComparer.OrdinalIgnoreCase,
        new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })));

    /// <summary>True if <paramref name="name"/> (one path segment) is a device name, with or without an extension.</summary>
    public static bool IsReserved(string name) => Names.Contains(name.Split('.')[0]);
}

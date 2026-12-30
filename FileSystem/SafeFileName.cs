using System.Buffers;

namespace TestProject.FileSystem;

/// <summary>
/// Upload file-name validation.
///
/// Contract:
///  * Take the part after the last '/' OR '\' on EVERY OS (browsers and tools send both; Path.GetFileName on Linux
///    would not split on '\').
///  * Throw InvalidNameException when the result is: null/empty/whitespace; "." or ".."; contains any of
///    &lt; &gt; : " | ? * or a control char (0-31) — a fixed Windows set so behaviour is the same on every OS;
///    ends with '.' or ' '; a reserved device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9, case-insensitive,
///    with or without extension, e.g. "con.txt"); longer than 255 chars.
///  * Otherwise return the name unchanged (no trimming, no renaming).
/// </summary>
public static class SafeFileName
{
    private static readonly char[] Separators = ['/', '\\'];

    // Fixed Windows set on every OS. Control chars are 0-31 only: char.IsControl would also reject DEL and C1 (127-159), which are legal.
    private static readonly SearchValues<char> InvalidChars = SearchValues.Create(
        "<>:\"|?*" + new string(Enumerable.Range(0, 32).Select(i => (char)i).ToArray()));

    public static string Validate(string? clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName))
            throw new InvalidNameException(clientName, "empty");

        var name = clientName[(clientName.LastIndexOfAny(Separators) + 1)..];   // no separator: -1 + 1 == 0, the whole name

        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidNameException(clientName, "no file name");
        if (name is "." or "..")
            throw new InvalidNameException(clientName, "reserved name");
        if (name.Length > 255)
            throw new InvalidNameException(clientName, "too long");
        if (name.EndsWith('.') || name.EndsWith(' '))
            throw new InvalidNameException(clientName, "trailing dot or space");
        if (name.AsSpan().ContainsAny(InvalidChars))
            throw new InvalidNameException(clientName, "invalid character");
        if (ReservedDeviceNames.IsReserved(name))
            throw new InvalidNameException(clientName, "reserved device name");

        return name;
    }

    /// <summary>
    /// For names the user types (rename, copy as): the same rules, but a separator is an error rather than something
    /// to strip. Renaming to "x/y" must fail, not quietly become "y".
    /// </summary>
    public static string ValidateExact(string? name)
    {
        if (name is not null && name.IndexOfAny(Separators) >= 0)
            throw new InvalidNameException(name, @"a name can't contain '/' or '\'");
        return Validate(name);
    }
}

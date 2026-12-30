using TestProject.FileSystem;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>Upload name validation: representative inputs per rule.</summary>
public sealed class SafeFileNameTests
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../evil.txt", "evil.txt")]                // only the last segment is kept ...
    [InlineData("C:\\fakepath\\photo.jpg", "photo.jpg")]       // ... split on '\' on every OS (what browsers send)
    [InlineData("résumé 📄.pdf", "résumé 📄.pdf")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("del\u007Fchar.txt", "del\u007Fchar.txt")]   // DEL (127) is legal: control chars are 0-31 only
    public void Accepts_and_strips_directories(string input, string expected)
        => Assert.Equal(expected, SafeFileName.Validate(input));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("dir/")]                     // directories only, no file name
    [InlineData("name.")]                    // trailing dot ...
    [InlineData("name ")]                    // ... or space
    [InlineData("nul\0.txt")]                // control chars: first of 0-31 ...
    [InlineData("a\u001fb")]                 // ... and last
    [InlineData("con.txt")]                  // reserved device name (rule: ReservedDeviceNamesTests)
    public void Rejects(string? input)
        => Assert.Throws<InvalidNameException>(() => SafeFileName.Validate(input));

    [Fact]
    public void Rejects_every_windows_invalid_character()
    {
        foreach (var c in "<>:\"|?*")
            Assert.Throws<InvalidNameException>(() => SafeFileName.Validate($"a{c}b"));
    }

    [Fact]
    public void Distinguishes_empty_from_no_file_name()
    {
        Assert.Contains("empty", Assert.Throws<InvalidNameException>(() => SafeFileName.Validate("")).Message);
        Assert.Contains("no file name", Assert.Throws<InvalidNameException>(() => SafeFileName.Validate("dir/")).Message);
    }

    [Theory]
    [InlineData("sub/b.txt")]
    [InlineData(@"..\b.txt")]
    public void ValidateExact_refuses_a_path_instead_of_stripping_it(string name)
        => Assert.Contains("can't contain", Assert.Throws<InvalidNameException>(() => SafeFileName.ValidateExact(name)).Message);

    [Fact]
    public void ValidateExact_applies_the_same_rules_to_bare_names()
    {
        Assert.Equal("b.txt", SafeFileName.ValidateExact("b.txt"));
        Assert.Throws<InvalidNameException>(() => SafeFileName.ValidateExact("con.txt"));
    }

    [Fact]
    public void Rejects_names_over_255_chars()
    {
        Assert.Equal(new string('a', 255), SafeFileName.Validate(new string('a', 255)));
        Assert.Throws<InvalidNameException>(() => SafeFileName.Validate(new string('a', 256)));
    }
}

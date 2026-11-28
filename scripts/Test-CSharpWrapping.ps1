#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
$directory = Join-Path ([System.IO.Path]::GetTempPath()) "CC2Moonraker-format-$([guid]::NewGuid().ToString('N'))"
$scripts = Join-Path $directory 'scripts'
$formatter = Join-Path $scripts 'Format-CSharpWrapping.ps1'
$fixture = Join-Path $directory 'Fixture.cs'
try {
    New-Item -ItemType Directory -Path $scripts | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Format-CSharpWrapping.ps1') -Destination $formatter
    $lines = @{}
    foreach ($length in @(299, 300, 301)) {
        $prefix = "  string Length$length = string.Concat(`""
        $suffix = '", "b");'
        $lines[$length] = $prefix + ('a' * ($length - $prefix.Length - $suffix.Length)) + $suffix
    }
    $guarded = @'
  string Comment = string.Concat(
    "a", // Keep the comment attached to its argument.
    "b");
  string Directive = string.Concat(
#if TEST
    "a",
#else
    "b",
#endif
    "c");
  string Raw = """
    first line
    second line
    """;
'@
    $source = "class Fixture {`n"
    foreach ($length in @(299, 300, 301)) {
        $source += $lines[$length].Replace('string.Concat(', "string.Concat(`n    ") + "`n"
    }
    $source += $guarded + "`n" + @'
  string Name {
    get;
    set;
  }
  // Value documentation must remain intact.
  static string Value() =>
    string.Concat("a", "b");
  System.Func<string> Work = () => {
    return
      string.Concat(
      "a", "b");
  };
}
'@
    [System.IO.File]::WriteAllText($fixture, $source, [System.Text.UTF8Encoding]::new($false))
    & $formatter
    $result = [System.IO.File]::ReadAllText($fixture)
    if (-not $result.Contains($lines[299])) { throw 'A 299-character continuation was not joined.' }
    foreach ($length in @(300, 301)) {
        if ($result.Contains($lines[$length])) { throw "A $length-character continuation was incorrectly joined." }
    }
    if (-not $result.Contains($guarded)) { throw 'Comments, directives, or multiline string contents changed.' }
    if (-not $result.Contains('string Name { get; set; }')) { throw 'A short automatic property remained wrapped.' }
    if (-not $result.Contains('static string Value() => string.Concat("a", "b");')) { throw 'A short expression-bodied method remained wrapped.' }
    if (-not $result.Contains("// Value documentation must remain intact.`n  static string Value()")) { throw 'Leading method documentation changed.' }
    if (-not $result.Contains("Work = () => {`n") -or -not $result.Contains('return string.Concat("a", "b");')) {
        throw 'A statement block was collapsed or its short inner expression remained wrapped.'
    }
    & $formatter -VerifyOnly
    & $formatter
    if ($result -ne [System.IO.File]::ReadAllText($fixture)) { throw 'The wrapping helper is not idempotent.' }
    Write-Output 'C# wrapping regressions passed: exact threshold, trivia/literals, automatic properties, statement blocks, and idempotence.'
} finally {
    foreach ($path in @($fixture, $formatter, $scripts, $directory)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
}

#Requires -Version 7.0

param(
    [switch] $VerifyOnly
)

$ErrorActionPreference = 'Stop'
$directory = Split-Path -Parent $PSScriptRoot
$limit = 300
$changed = 0

if (-not ('Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree' -as [type])) {
    [System.Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')) | Out-Null
    [System.Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')) | Out-Null
}
$normalize = [Microsoft.CodeAnalysis.SyntaxNodeExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'NormalizeWhitespace' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 4
}
$normalize = $normalize.MakeGenericMethod([Microsoft.CodeAnalysis.SyntaxNode])

foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.cs' -File) {
    $source = [System.IO.File]::ReadAllText($file.FullName)
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
    $root = $tree.GetRoot()
    $edits = [System.Collections.Generic.List[object]]::new()
    $nodes = $root.DescendantNodes() | Where-Object {
        $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax] -or
        ([Microsoft.CodeAnalysis.CSharp.SyntaxKind]$_.RawKind).ToString() -in @(
            'ArgumentList', 'ParameterList', 'TypeArgumentList', 'TypeParameterList',
            'BaseList', 'AttributeArgumentList', 'TypeParameterConstraintClause', 'AccessorList',
            'MethodDeclaration', 'PropertyDeclaration', 'FieldDeclaration', 'LocalDeclarationStatement',
            'ExpressionStatement', 'ReturnStatement', 'ThrowStatement', 'ArrowExpressionClause', 'EqualsValueClause'
        )
    } | Sort-Object { $_.Span.Length } -Descending

    foreach ($node in $nodes) {
        $span = $node.Span
        $text = $source.Substring($span.Start, $span.Length)
        if (-not $text.Contains("`n")) { continue }
        if (@($node.DescendantNodes() | Where-Object {
            $_.RawKind -eq [int][Microsoft.CodeAnalysis.CSharp.SyntaxKind]::Block
        }).Count -ne 0) { continue }
        if (@($node.DescendantTokens() | Where-Object { $_.Text.Contains("`n") }).Count -ne 0) { continue }
        if (@($node.DescendantTrivia() | Where-Object {
            $_.Span.Start -ge $span.Start -and $_.Span.End -le $span.End -and
            $_.RawKind -notin @(
                [int][Microsoft.CodeAnalysis.CSharp.SyntaxKind]::WhitespaceTrivia,
                [int][Microsoft.CodeAnalysis.CSharp.SyntaxKind]::EndOfLineTrivia
            )
        }).Count -ne 0) { continue }
        if (@($edits | Where-Object {
            $span.Start -lt $_.End -and $span.End -gt $_.Start
        }).Count -ne 0) { continue }

        $replacement = $normalize.Invoke($null, @($node.PSObject.BaseObject, '', ' ', $false)).ToString()
        $lineStart = $source.LastIndexOf("`n", $span.Start)
        $lineStart = if ($lineStart -lt 0) { 0 } else { $lineStart + 1 }
        $lineEnd = $source.IndexOf("`n", $span.End)
        if ($lineEnd -lt 0) { $lineEnd = $source.Length }
        $length = $span.Start - $lineStart + $replacement.Length + $lineEnd - $span.End
        if ($length -ge $limit) { continue }
        $edits.Add([pscustomobject]@{ Start = $span.Start; End = $span.End; Text = $replacement })
    }

    if ($edits.Count -eq 0) { continue }
    if ($VerifyOnly) { throw "$($file.Name) has $($edits.Count) optional wrapped expressions below $limit characters." }
    $result = $source
    foreach ($edit in $edits | Sort-Object Start -Descending) {
        $result = $result.Remove($edit.Start, $edit.End - $edit.Start).Insert($edit.Start, $edit.Text)
    }

    $before = @($root.DescendantTokens() | ForEach-Object { "$($_.RawKind):$($_.Text)" })
    $afterRoot = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($result).GetRoot()
    $after = @($afterRoot.DescendantTokens() | ForEach-Object { "$($_.RawKind):$($_.Text)" })
    if ($before.Count -ne $after.Count -or (Compare-Object $before $after -SyncWindow 0)) {
        throw "Wrapping changed C# tokens in $($file.Name); the file was not written."
    }
    [System.IO.File]::WriteAllText($file.FullName, $result, [System.Text.UTF8Encoding]::new($false))
    $changed += $edits.Count
}

Write-Output "C# wrapping check passed; $changed optional continuations joined below $limit characters."

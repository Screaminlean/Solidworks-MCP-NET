<#
.SYNOPSIS
  Packs the Claude Desktop extension (.mcpb) and the skill-only Claude plugin (.zip) into <OutDir> (the repo's .\publish folder),
  and writes the end-user README.md (from docs\README.md) plus README.pdf next to them.
  Called by the PackageBundles target in Solidworks-MCP-NET.csproj after "dotnet publish"; all values come from the csproj,
  so nothing here or in the manifests needs a manual version bump.
  Placeholders in the source files: __VERSION__, __NAME__ (lower-cased), __TITLE__ (assembly name), __DESCRIPTION__, __AUTHOR__.
#>
param(
    [Parameter(Mandatory)] [string] $ExePath,
    [Parameter(Mandatory)] [string] $IconPath,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Name,
    [Parameter(Mandatory)] [string] $Description,
    [Parameter(Mandatory)] [string] $Author,
    [Parameter(Mandatory)] [string] $OutDir
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if (-not (Test-Path $ExePath)) { throw "Published exe not found: $ExePath" }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$Version' must be major.minor.patch (see csproj Var-Version)." }

$pkgName = $Name.ToLowerInvariant()
$json = { param($s) $s.Replace('\', '\\').Replace('"', '\"') }   # escape for a JSON string value
$tokens = @{
    '__VERSION__'     = $Version
    '__NAME__'        = $pkgName
    '__TITLE__'       = $Name
    '__DESCRIPTION__' = (& $json $Description)
    '__AUTHOR__'      = (& $json $Author)
}
function Expand-Tokens($text, $map) {
    foreach ($k in $map.Keys) { $text = $text.Replace($k, $map[$k]) }
    if ($text -match '__[A-Z]+__') { throw "Unreplaced placeholder: $($Matches[0])" }
    $text
}
$utf8 = New-Object Text.UTF8Encoding $false

New-Item -ItemType Directory $OutDir -Force | Out-Null
$stage = Join-Path ([IO.Path]::GetTempPath()) ("swmcp-pack-" + [guid]::NewGuid().ToString("N"))

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

# zip with forward-slash entry names (Compress-Archive in Windows PowerShell 5.1 writes backslashes)
function New-Package($sourceDir, $target) {
    if (Test-Path $target) { Remove-Item $target -Force }
    $zip = [System.IO.Compression.ZipFile]::Open($target, 'Create')
    try {
        $base = (Resolve-Path $sourceDir).Path.TrimEnd('\')
        Get-ChildItem $base -Recurse -Force -File | ForEach-Object {
            $entry = $_.FullName.Substring($base.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $entry, 'Optimal')
        }
    } finally { $zip.Dispose() }
    "{0}  ({1:N1} MB)" -f $target, ((Get-Item $target).Length / 1MB)
}

# --- minimal Markdown -> HTML (headings, paragraphs, lists, fenced code, quotes, inline code/bold/links, raw <img>) ---
function ConvertTo-HtmlInline($s) {
    $imgs = New-Object System.Collections.ArrayList
    $s = [regex]::Replace($s, '<img\b[^>]*>', { param($m) [void]$imgs.Add($m.Value); "@@IMG$($imgs.Count - 1)@@" })
    $s = [System.Net.WebUtility]::HtmlEncode($s)
    $s = [regex]::Replace($s, '`([^`]+)`', '<code>$1</code>')
    $s = [regex]::Replace($s, '\*\*([^*]+)\*\*', '<strong>$1</strong>')
    $s = [regex]::Replace($s, '\[([^\]]+)\]\(([^)]+)\)', '<a href="$2">$1</a>')
    for ($i = 0; $i -lt $imgs.Count; $i++) { $s = $s.Replace("@@IMG$i@@", $imgs[$i]) }
    $s
}
function ConvertFrom-MarkdownSimple($md) {
    $out = New-Object Text.StringBuilder
    $lines = $md -split "`r?`n"
    # one state object shared with the flush block (script-block scoping would otherwise copy the variables)
    $st = @{ para = New-Object System.Collections.ArrayList; quote = New-Object System.Collections.ArrayList; list = $null }
    $inCode = $false
    $flush = {
        if ($st.para.Count) { [void]$out.AppendLine("<p>" + (ConvertTo-HtmlInline ($st.para -join ' ')) + "</p>"); $st.para.Clear() }
        if ($st.quote.Count) { [void]$out.AppendLine("<blockquote>" + (ConvertTo-HtmlInline ($st.quote -join ' ')) + "</blockquote>"); $st.quote.Clear() }
        if ($st.list) { [void]$out.AppendLine("</$($st.list)>"); $st.list = $null }
    }
    foreach ($line in $lines) {
        if ($line -match '^```') {
            if ($inCode) { [void]$out.AppendLine("</code></pre>"); $inCode = $false }
            else { & $flush; [void]$out.Append("<pre><code>"); $inCode = $true }
            continue
        }
        if ($inCode) { [void]$out.AppendLine([System.Net.WebUtility]::HtmlEncode($line)); continue }
        if ($line -match '^(#{1,3})\s+(.*)$') { & $flush; $n = $Matches[1].Length; [void]$out.AppendLine("<h$n>" + (ConvertTo-HtmlInline $Matches[2]) + "</h$n>"); continue }
        if ($line -match '^\s*[-*]\s+(.*)$') {
            $item = $Matches[1]
            if ($st.list -ne 'ul') { & $flush; [void]$out.AppendLine("<ul>"); $st.list = 'ul' }
            [void]$out.AppendLine("<li>" + (ConvertTo-HtmlInline $item) + "</li>"); continue
        }
        if ($line -match '^\s*\d+\.\s+(.*)$') {
            $item = $Matches[1]
            if ($st.list -ne 'ol') { & $flush; [void]$out.AppendLine("<ol>"); $st.list = 'ol' }
            [void]$out.AppendLine("<li>" + (ConvertTo-HtmlInline $item) + "</li>"); continue
        }
        if ($line -match '^>\s?(.*)$') { $q = $Matches[1]; if ($st.para.Count -or $st.list) { & $flush }; [void]$st.quote.Add($q); continue }
        if ($line.Trim() -eq '') { & $flush; continue }
        if ($st.list -or $st.quote.Count) { & $flush }
        [void]$st.para.Add($line.Trim())
    }
    & $flush
    $out.ToString()
}

function Find-Browser {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe")
    $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}

try {
    # 1. extension (.mcpb): manifest + server + icon
    # 2. plugin (.zip): skill only. The server comes from the extension, so the plugin must not register a second one.
    foreach ($dir in "extension", "plugin") {
        $dest = Join-Path $stage $dir
        Copy-Item (Join-Path $root $dir) $dest -Recurse
        Copy-Item $IconPath (Join-Path $dest "icon.png")
        if ($dir -eq "extension") {
            New-Item -ItemType Directory (Join-Path $dest "server") | Out-Null
            Copy-Item $ExePath (Join-Path $dest "server")
        }
        Get-ChildItem $dest -Recurse -File -Include *.json, *.md | ForEach-Object {
            $text = [IO.File]::ReadAllText($_.FullName)
            $new = Expand-Tokens $text $tokens
            if ($_.Extension -eq '.json') { try { $null = $new | ConvertFrom-Json } catch { throw "$($_.Name) is not valid JSON after stamping: $_" } }
            if ($new -ne $text) { [IO.File]::WriteAllText($_.FullName, $new, $utf8) }
        }
    }
    New-Package (Join-Path $stage "extension") (Join-Path $OutDir "$pkgName-$Version.mcpb")
    New-Package (Join-Path $stage "plugin")    (Join-Path $OutDir "$pkgName-plugin-$Version.zip")

    # 3. loose files the README refers to
    Copy-Item $ExePath (Join-Path $OutDir "$($Name.ToLower())-$Version.exe") -Force
    Copy-Item $IconPath (Join-Path $OutDir "icon.png") -Force

    # 4. end-user README.md and README.pdf
    $readmeSrc = Join-Path $root "docs\README.md"
    $md = Expand-Tokens ([IO.File]::ReadAllText($readmeSrc, $utf8)) $tokens
    $readmeOut = Join-Path $OutDir "README.md"
    [IO.File]::WriteAllText($readmeOut, $md, $utf8)

    $css = @"
body{font-family:'Segoe UI',Arial,sans-serif;font-size:11pt;line-height:1.5;color:#1b1f24;max-width:760px;margin:0 auto}
h1{font-size:20pt;border-bottom:2px solid #1d4f7a;padding-bottom:6px}h2{font-size:14pt;color:#1d4f7a;margin-top:22px}
code{font-family:Consolas,monospace;background:#eef2f6;padding:1px 4px;border-radius:3px;font-size:10pt}
pre{background:#eef2f6;padding:10px 12px;border-radius:5px;overflow-x:auto;page-break-inside:avoid}pre code{background:none;padding:0}
blockquote{margin:10px 0;padding:6px 14px;border-left:4px solid #ff9f1c;background:#fff7ea}
li{margin:3px 0}img{vertical-align:middle}h1,h2{break-after:avoid;page-break-after:avoid}
"@
    $html = "<!DOCTYPE html><html><head><meta charset=`"utf-8`"><title>$Name $Version</title><style>$css</style></head><body>" +
            (ConvertFrom-MarkdownSimple $md) + "</body></html>"
    $htmlPath = Join-Path $OutDir "README.html.tmp.html"
    [IO.File]::WriteAllText($htmlPath, $html, $utf8)

    $pdfPath = Join-Path $OutDir "README.pdf"
    $browser = Find-Browser
    if (-not $browser) {
        Write-Warning "Edge or Chrome not found: README.pdf was not created."
    } else {
        if (Test-Path $pdfPath) { Remove-Item $pdfPath -Force }
        $profile = Join-Path $stage "browser-profile"
        $args = @("--headless=new", "--disable-gpu", "--no-pdf-header-footer", "--user-data-dir=`"$profile`"",
                  "--print-to-pdf=`"$pdfPath`"", ([Uri]$htmlPath).AbsoluteUri)
        $p = Start-Process $browser -ArgumentList $args -PassThru -WindowStyle Hidden
        if (-not $p.WaitForExit(60000)) { $p.Kill(); Write-Warning "Browser timed out creating README.pdf." }
        if (Test-Path $pdfPath) { "{0}  ({1:N0} KB)" -f $pdfPath, ((Get-Item $pdfPath).Length / 1KB) }
        else { Write-Warning "README.pdf was not created." }
    }
    Remove-Item $htmlPath -Force -ErrorAction SilentlyContinue
    "$readmeOut"
} finally {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }
}

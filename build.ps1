param(
    [string]$WebView2SdkDirectory
)

$ErrorActionPreference = 'Stop'
$version = '1.0.4078.44'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    throw 'The 64-bit .NET Framework C# compiler was not found.'
}

if (!$WebView2SdkDirectory) {
    $cache = Join-Path $PSScriptRoot '.build'
    $WebView2SdkDirectory = Join-Path $cache "webview2-$version"
    $loaderPath = Join-Path $WebView2SdkDirectory 'runtimes\win-x64\native\WebView2Loader.dll'
    if (!(Test-Path -LiteralPath $loaderPath)) {
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $archive = Join-Path $cache "webview2-$version.zip"
        $url = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg"
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
        Expand-Archive -LiteralPath $archive -DestinationPath $WebView2SdkDirectory -Force
    }
}

$core = Join-Path $WebView2SdkDirectory 'lib\net462\Microsoft.Web.WebView2.Core.dll'
$loader = Join-Path $WebView2SdkDirectory 'runtimes\win-x64\native\WebView2Loader.dll'
if (!(Test-Path -LiteralPath $core)) {
    $core = Join-Path $WebView2SdkDirectory 'WebView2.Core.dll'
    $loader = Join-Path $WebView2SdkDirectory 'WebView2Loader.dll'
}
if (!(Test-Path -LiteralPath $core)) {
    $core = Join-Path $WebView2SdkDirectory 'Microsoft.Web.WebView2.Core.dll'
    $loader = Join-Path $WebView2SdkDirectory 'WebView2Loader.dll'
}
foreach ($dependency in @($core, $loader)) {
    if (!(Test-Path -LiteralPath $dependency -PathType Leaf)) {
        throw "Missing WebView2 SDK dependency: $dependency"
    }
}

$source = Join-Path $PSScriptRoot 'src\SubtitleWorkbenchDesktop.cs'
$html = Join-Path $PSScriptRoot 'src\subtitle-workbench.html'
$markdownScript = Join-Path $PSScriptRoot 'third-party\marked\marked.umd.js'
$markdownLicense = Join-Path $PSScriptRoot 'third-party\marked\LICENSE.md'
$archiveHttps = Join-Path $PSScriptRoot 'third-party\archive-https'
$archiveCurl = Join-Path $archiveHttps 'curl.exe'
$archiveCa = Join-Path $archiveHttps 'cacert.pem'
$archiveNotice = Join-Path $archiveHttps 'NOTICE.txt'
$aria2Directory = Join-Path $PSScriptRoot 'third-party\aria2\aria2-1.37.0-win-64bit-build1'
$aria2Exe = Join-Path $aria2Directory 'aria2c.exe'
$aria2License = Join-Path $aria2Directory 'COPYING'
$aria2OpenSslLicense = Join-Path $aria2Directory 'LICENSE.OpenSSL'
$aria2Notice = Join-Path $PSScriptRoot 'third-party\aria2\NOTICE.txt'
foreach ($asset in @($archiveCurl, $archiveCa, $archiveNotice)) {
    if (!(Test-Path -LiteralPath $asset -PathType Leaf)) { throw "Missing resource search asset: $asset" }
}
foreach ($asset in @($aria2Exe, $aria2License, $aria2OpenSslLicense, $aria2Notice)) {
    if (!(Test-Path -LiteralPath $asset -PathType Leaf)) { throw "Missing BitTorrent download asset: $asset" }
}
foreach ($asset in @($markdownScript, $markdownLicense)) {
    if (!(Test-Path -LiteralPath $asset -PathType Leaf)) { throw "Missing Markdown renderer asset: $asset" }
}
$page = [IO.File]::ReadAllText($html)
$markdown = [IO.File]::ReadAllText($markdownScript)
$markdownMarker = '<!-- bundled-markdown -->'
if (!$page.Contains($markdownMarker) -or $markdown -match '</script') {
    throw 'Unable to embed the Markdown renderer in the desktop page.'
}
$pageDirectory = Join-Path $PSScriptRoot '.build'
New-Item -ItemType Directory -Path $pageDirectory -Force | Out-Null
$embeddedHtml = Join-Path $pageDirectory 'subtitle-workbench.embedded.html'
[IO.File]::WriteAllText($embeddedHtml, $page.Replace($markdownMarker, "<script>`n$markdown`n</script>"))
$outDirectory = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $outDirectory -Force | Out-Null
$out = Join-Path $outDirectory 'SubtitleWorkbench.exe'
$arguments = @(
    '/nologo', '/target:winexe', '/platform:x64', '/codepage:65001', "/out:$out",
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Net.Http.dll',
    '/reference:System.Web.Extensions.dll',
    '/reference:System.Security.dll',
    "/reference:$core",
    "/resource:$core,SubtitleWorkbench.Core.dll",
    "/resource:$loader,SubtitleWorkbench.Loader.dll",
    "/resource:$embeddedHtml,SubtitleWorkbench.Page.html",
    "/resource:$markdownLicense,SubtitleWorkbench.MarkedLicense.md",
    "/resource:$archiveCurl,SubtitleWorkbench.ArchiveCurl.exe",
    "/resource:$archiveCa,SubtitleWorkbench.ArchiveCerts.pem",
    "/resource:$archiveNotice,SubtitleWorkbench.ArchiveNotice.txt",
    "/resource:$aria2Exe,SubtitleWorkbench.Aria2.exe",
    "/resource:$aria2License,SubtitleWorkbench.Aria2License.txt",
    "/resource:$aria2OpenSslLicense,SubtitleWorkbench.Aria2OpenSSL.txt",
    "/resource:$aria2Notice,SubtitleWorkbench.Aria2Notice.txt",
    $source,
    (Join-Path $PSScriptRoot 'src\ResourceDownloads.cs'),
    (Join-Path $PSScriptRoot 'src\EmbeddedTorrentSources.cs'),
    (Join-Path $PSScriptRoot 'src\TorrentDownloads.cs'),
    (Join-Path $PSScriptRoot 'src\SubtitleDownloads.cs')
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE." }
Write-Output $out

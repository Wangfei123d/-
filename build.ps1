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
foreach ($dependency in @($core, $loader)) {
    if (!(Test-Path -LiteralPath $dependency -PathType Leaf)) {
        throw "Missing WebView2 SDK dependency: $dependency"
    }
}

$source = Join-Path $PSScriptRoot 'src\SubtitleWorkbenchDesktop.cs'
$html = Join-Path $PSScriptRoot 'src\subtitle-workbench.html'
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
    "/resource:$html,SubtitleWorkbench.Page.html",
    $source
)
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE." }
Write-Output $out

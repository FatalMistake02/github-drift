[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$DotnetPath
)

$ErrorActionPreference = "Stop"

$repoRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$pluginDirectory = Join-Path $repoRoot "plugin"
$pluginProject = Join-Path $pluginDirectory "GitHubPlugin.csproj"
$buildDirectory = Join-Path $pluginDirectory "bin\$Configuration\net8.0"
$packageRoot = Join-Path $repoRoot "package"
$packageDirectory = Join-Path $packageRoot "GitHub"
$zipPath = Join-Path $repoRoot "GitHub.zip"
$stagingDirectory = Join-Path $packageRoot (".GitHub-staging-" + [Guid]::NewGuid().ToString("N"))
$stagingZip = Join-Path $repoRoot ("GitHub-" + [Guid]::NewGuid().ToString("N") + ".zip")

$dotnet = $DotnetPath
if ([string]::IsNullOrWhiteSpace($dotnet)) {
    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    $dotnet = if ($dotnetCommand) {
        $dotnetCommand.Source
    } else {
        "C:\Program Files\dotnet\dotnet.exe"
    }
}

if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    throw "The .NET SDK could not be found."
}

try {
    & $dotnet build $pluginProject -c $Configuration
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }

    $packageFiles = @(
        "GitHubPlugin.dll",
        "GitHubPlugin.deps.json",
        "plugin.json",
        "settings.html",
        "settings.json",
        "LICENSE"
    )
    foreach ($fileName in $packageFiles) {
        $sourcePath = Join-Path $buildDirectory $fileName
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
            throw "The build did not produce required package file '$fileName'."
        }
    }

    $iconPath = Join-Path $buildDirectory "assets\icon.svg"
    if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) {
        throw "The build did not produce required package file 'assets\icon.svg'."
    }

    New-Item -ItemType Directory -Path (Join-Path $stagingDirectory "assets") -Force | Out-Null
    foreach ($fileName in $packageFiles) {
        Copy-Item -LiteralPath (Join-Path $buildDirectory $fileName) -Destination $stagingDirectory
    }
    Copy-Item -LiteralPath $iconPath -Destination (Join-Path $stagingDirectory "assets")

    Compress-Archive -Path (Join-Path $stagingDirectory "*") -DestinationPath $stagingZip -Force

    if (Test-Path -LiteralPath $packageDirectory) {
        Remove-Item -LiteralPath $packageDirectory -Recurse -Force
    }

    Move-Item -LiteralPath $stagingDirectory -Destination $packageDirectory
    Move-Item -LiteralPath $stagingZip -Destination $zipPath -Force
    Write-Host "Created $zipPath"
}
finally {
    if (Test-Path -LiteralPath $stagingDirectory) {
        Remove-Item -LiteralPath $stagingDirectory -Recurse -Force
    }

    if (Test-Path -LiteralPath $stagingZip) {
        Remove-Item -LiteralPath $stagingZip -Force
    }
}

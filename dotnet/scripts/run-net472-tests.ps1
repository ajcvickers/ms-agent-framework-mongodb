#Requires -Version 7.2
<#
.SYNOPSIS
    Runs all the .NET Framework (net472) tests on Windows, including the Integration tests, which the Windows CI job
    cannot run (it runs the net472 unit tests only: it has no Docker).

.DESCRIPTION
    Builds tests/MongoDB.AgentFramework.Tests for net472 and runs `dotnet test --framework net472`. Tests tagged
    Category=Integration start an Atlas Local container through Testcontainers, so by default this needs Docker
    Desktop in Linux-container mode, and MONGODB_URI and ATLAS_URI are unset for the run (the caller's values are
    restored afterwards). Pass -MongoUri to run against an existing deployment instead (the standalone-server
    capability tests are then skipped). Fails when the filter matches no tests, because `dotnet test` exits 0 in
    that case; otherwise exits with dotnet's exit code. NuGet audit stays on: a vulnerable package fails restore.

    To validate this script, run the second example below on a Windows machine and check the console shows the
    tests running on net472.

.PARAMETER Filter
    A `dotnet test --filter` expression. Default: every test.

.PARAMETER MongoUri
    Optional connection string of an existing deployment. Default: unset, so each test process starts its own container.

.PARAMETER Configuration
    Build configuration. Default: Release.

.EXAMPLE
    ./scripts/run-net472-tests.ps1 -Filter "Category!=Integration"

.EXAMPLE
    ./scripts/run-net472-tests.ps1 -Filter "Category=integration-persistence"
#>
[CmdletBinding()]
param(
    [string] $Filter,
    [string] $MongoUri,
    [string] $Configuration = 'Release'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) {
    throw 'run-net472-tests.ps1 must run on Windows: .NET Framework tests can only run there.'
}

$originalMongoUri = $env:MONGODB_URI
$originalAtlasUri = $env:ATLAS_URI
$dotnetRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Push-Location $dotnetRoot
try {
    if ($MongoUri) {
        $env:MONGODB_URI = $MongoUri
    }
    else {
        Remove-Item Env:MONGODB_URI -ErrorAction SilentlyContinue
    }
    # Never inherited: with -MongoUri the tests use MONGODB_URI, without it each process starts its own container.
    Remove-Item Env:ATLAS_URI -ErrorAction SilentlyContinue

    $project = 'tests/MongoDB.AgentFramework.Tests/MongoDB.AgentFramework.Tests.csproj'
    $arguments = @('test', $project, '--framework', 'net472', '--configuration', $Configuration,
        '--blame-hang-timeout', '10m', '--blame-hang-dump-type', 'none',
        '--logger', 'console;verbosity=normal')
    if ($Filter) {
        $arguments += @('--filter', $Filter)
    }

    # Show the output as it arrives and keep a copy to look for the no-tests warning.
    $captured = @()
    & dotnet @arguments 2>&1 | ForEach-Object { "$_" } | Tee-Object -Variable captured
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 0 -and ($captured -match 'No test matches the given testcase filter')) {
        throw 'The test run matched no tests (check -Filter).'
    }

    exit $exitCode
}
finally {
    $env:MONGODB_URI = $originalMongoUri
    $env:ATLAS_URI = $originalAtlasUri
    Pop-Location
}

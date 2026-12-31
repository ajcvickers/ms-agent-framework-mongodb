#requires -Version 7.0

# Runs a sample with the settings of a .env file: samples/.env unless -EnvironmentFile names another.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet(
        'HistoryQuickstart',
        'IncrementalIngestionQuickstart',
        'MemoryAndRAG',
        'MemoryQuickstart',
        'MongoDBDocumentLoader',
        'OnDemandRetrievalTool',
        'ParentDocumentRAGQuickstart',
        'RAGQuickstart',
        'SessionPersistenceQuickstart',
        'StructuredMetadataRetrieval',
        'WorkflowCheckpointResumeQuickstart',
        'WorkflowRetrieval')]
    [string] $Sample,

    [string] $EnvironmentFile = (Join-Path $PSScriptRoot '.env')
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $EnvironmentFile -PathType Leaf)) {
    throw "There is no '$EnvironmentFile'. Copy '$(Join-Path $PSScriptRoot '.env.example')' to it and change what differs."
}

$added = @()
try {
    foreach ($entry in Get-Content -LiteralPath $EnvironmentFile) {
        $line = $entry.Trim()
        if ($line.Length -eq 0 -or $line.StartsWith('#')) {
            continue
        }

        # The entry may hold a password, so the message does not repeat it.
        if ($line -notmatch '^([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$') {
            throw "A line of '$EnvironmentFile' is not NAME=VALUE."
        }

        $name = $Matches[1]
        if ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name))) {
            [Environment]::SetEnvironmentVariable($name, $Matches[2].Trim().Trim('"', "'"))
            $added += $name
        }
    }

    & dotnet run --project (Join-Path $PSScriptRoot $Sample)
}
finally {
    # Otherwise they would stay in this PowerShell session and win over a changed file. $null would arrive as an empty text.
    $added | ForEach-Object { [Environment]::SetEnvironmentVariable($_, [NullString]::Value) }
}

exit $LASTEXITCODE

#Requires -Version 7.0

# Verifies the NuGet signature of every package in the full dependency graph,
# runnable locally before pushing. When the repository has a NuGet.config, its
# trusted-signer requirements are applied too.
#
# The graph is enumerated from the packages*.lock.json files (direct and
# transitive packages) plus .config/dotnet-tools.json. Packages must be in the
# local cache (run a restore first); missing ones are reported, not failed,
# since for example RID-specific packages only appear after a matching publish.

Set-Location -Path $PSScriptRoot

$globalPackagesFolder = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path -Path $HOME -ChildPath '.nuget' -AdditionalChildPath 'packages' }
Write-Output "NuGet global packages folder: '$globalPackagesFolder'."

$configArguments = if (Test-Path -Path 'NuGet.config' -PathType Leaf) { @('--configfile', 'NuGet.config') } else { @() }

$pairs = [System.Collections.Generic.List[string]]::new()

#Only the lock files that git tracks are part of the dependency graph; stray copies
#elsewhere in the working directory must not influence the result.
$lockFiles = @(& git ls-files -- 'packages*.lock.json' '**/packages*.lock.json')

if ($LASTEXITCODE -ne 0) {
    Write-Output 'git ls-files failed. This script must live inside the repository.'
    exit 1
}

foreach ($lockFile in $lockFiles) {
    $lockDocument = ConvertFrom-Json -InputObject (Get-Content -Path $lockFile -Raw)

    foreach ($frameworkProperty in $lockDocument.dependencies.PSObject.Properties) {
        foreach ($packageProperty in $frameworkProperty.Value.PSObject.Properties) {
            $dependency = $packageProperty.Value

            if ($dependency.type -ne 'Project' -and $null -ne $dependency.resolved) {
                $pairs.Add("$($packageProperty.Name)|$($dependency.resolved)")
            }
        }
    }
}

$toolsManifestPath = Join-Path -Path '.config' -ChildPath 'dotnet-tools.json'
if (Test-Path -Path $toolsManifestPath -PathType Leaf) {
    $toolsManifest = ConvertFrom-Json -InputObject (Get-Content -Path $toolsManifestPath -Raw)

    foreach ($toolProperty in $toolsManifest.tools.PSObject.Properties) {
        $pairs.Add("$($toolProperty.Name)|$($toolProperty.Value.version)")
    }
}

$uniquePairs = @($pairs | Sort-Object -Unique)
$total = $uniquePairs.Count
Write-Output "Verifying '$total' packages (direct + transitive + tools)."

$failedCount = 0
$missingCount = 0

foreach ($pair in $uniquePairs) {
    $id, $version = $pair -split '\|', 2
    $idLower = $id.ToLowerInvariant()
    $versionLower = $version.ToLowerInvariant()
    $packagePath = Join-Path -Path $globalPackagesFolder -ChildPath $idLower -AdditionalChildPath $versionLower, "$idLower.$versionLower.nupkg"

    if (-not (Test-Path -Path $packagePath -PathType Leaf)) {
        $missingCount++
        Write-Output "MISSING (not in local cache, skipping): '$id' '$version'."
        continue
    }

    $verifyOutput = & dotnet nuget verify --all $packagePath @configArguments 2>&1
    $exitCode = $LASTEXITCODE

    if ($exitCode -ne 0) {
        $failedCount++
        Write-Output "FAILED: '$id' '$version'."

        foreach ($line in $verifyOutput) {
            Write-Output $line.ToString()
        }
    }
    else {
        Write-Output "ok: '$id' '$version'."
    }
}

Write-Output ''
$verifiedCount = $total - $failedCount - $missingCount
Write-Output "Verified: '$verifiedCount', missing from cache: '$missingCount', failed: '$failedCount'."

if ($failedCount -gt 0) {
    Write-Output 'One or more package verifications failed.'
    exit 1
}

Write-Output 'All cached package verifications succeeded.'

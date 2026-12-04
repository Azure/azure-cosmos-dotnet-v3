#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('emulator', 'live')]
    [string] $Mode,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [Parameter(Mandatory)]
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $IsWindows) {
    throw 'Query-routing qualification requires Windows and native query planning.'
}

if ($Mode -eq 'live') {
    foreach ($profile in @('V1_EPK_OFF', 'V1_EPK_ON', 'V2_EPK_OFF', 'V2_EPK_ON')) {
        $name = "AZURE_COSMOS_QUERY_ROUTING_${profile}_CONNECTION_STRING"
        $value = [Environment]::GetEnvironmentVariable($name)
        if ([string]::IsNullOrWhiteSpace($value) -or $value.StartsWith('$(')) {
            throw "Required secret variable $name is not available."
        }
    }
}

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repositoryRoot 'Microsoft.Azure.Cosmos\tests\Microsoft.Azure.Cosmos.EmulatorTests\Microsoft.Azure.Cosmos.EmulatorTests.csproj'
$runDirectory = Join-Path ([IO.Path]::GetFullPath($ResultsDirectory)) ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory | Out-Null
$trxPath = Join-Path $runDirectory 'query-routing.trx'
$expected = [Collections.Generic.List[string]]::new()
$approvedSkips = @()

if ($Mode -eq 'emulator') {
    $filter = 'TestCategory=QueryRoutingEmulator'
    foreach ($compute in @('False', 'True')) {
        foreach ($transport in @(0, 1)) {
            foreach ($gatewayPlan in @('False', 'True')) {
                $expected.Add("ScopedQueriesAndContinuationAsync ($compute,$transport,$gatewayPlan)")
            }
        }
    }
}
else {
    $filter = 'TestCategory=QueryRoutingLive&TestCategory!=QueryRoutingCalibration'
    foreach ($profile in @('V1_EPK_OFF', 'V1_EPK_ON', 'V2_EPK_OFF', 'V2_EPK_ON')) {
        foreach ($shape in @('HashV1', 'HashV2', 'HPK')) {
            $expected.Add("AggregateRoutingAsync (`"$profile`",`"$shape`",0,False)")
            $expected.Add("AggregateRoutingAsync (`"$profile`",`"$shape`",1,False)")
            if ($profile.StartsWith('V2_')) {
                $expected.Add("AggregateRoutingAsync (`"$profile`",`"$shape`",2,False)")
            }
        }
        $expected.Add("ExplicitPrefixRangeRemainsAnExpensiveControlAsync (`"$profile`")")
    }
    $expected.Add('AggregateRoutingAsync ("V1_EPK_OFF","HPK",0,True)')
    $expected.Add('AggregateRoutingAsync ("V1_EPK_OFF","HPK",1,True)')
    $expected.Add('AggregateRoutingAsync ("V2_EPK_OFF","HPK",2,True)')
    # Remove this allowlist when the Gateway V2 backend-filter rewriting bug is fixed.
    $approvedSkips = @(
        'AggregateRoutingAsync ("V2_EPK_OFF","HPK",2,False)',
        'AggregateRoutingAsync ("V2_EPK_ON","HPK",2,False)',
        'AggregateRoutingAsync ("V2_EPK_OFF","HPK",2,True)'
    )
}

$originalMode = [Environment]::GetEnvironmentVariable('AZURE_COSMOS_QUERY_ROUTING_TEST_MODE')
$originalRequired = [Environment]::GetEnvironmentVariable('AZURE_COSMOS_QUERY_ROUTING_REQUIRED')
try {
    $env:AZURE_COSMOS_QUERY_ROUTING_TEST_MODE = $Mode
    $env:AZURE_COSMOS_QUERY_ROUTING_REQUIRED = 'true'
    & dotnet test $project --no-build --no-restore --framework net6.0 --configuration $Configuration /p:OS=Windows `
        --filter $filter --results-directory $runDirectory --logger 'trx;LogFileName=query-routing.trx' --verbosity minimal `
        -- RunConfiguration.MaxCpuCount=1 MSTest.Parallelize.Workers=1
    $testExitCode = $LASTEXITCODE

    if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
        throw "No current query-routing TRX was produced (dotnet test exit code $testExitCode)."
    }

    $document = [Xml.XmlDocument]::new()
    $document.XmlResolver = $null
    $document.Load($trxPath)
    $results = @($document.GetElementsByTagName('UnitTestResult') |
        Where-Object { $null -eq $_.SelectSingleNode('*[local-name()="InnerResults"]') })
    if ($results.Count -eq 0) {
        throw 'The query-routing TRX contains no leaf test results.'
    }

    $names = @($results | ForEach-Object { $_.GetAttribute('testName') })
    $duplicates = @($names | Group-Object -CaseSensitive | Where-Object Count -gt 1)
    $difference = @(Compare-Object -ReferenceObject $expected.ToArray() -DifferenceObject $names -CaseSensitive)
    if ($duplicates.Count -ne 0 -or $difference.Count -ne 0) {
        throw "The query-routing case matrix changed: expected $($expected.Count) distinct cases, found $($results.Count)."
    }

    $problems = [Collections.Generic.List[string]]::new()
    if ($testExitCode -ne 0) {
        $problems.Add("dotnet test exited with code $testExitCode.")
    }
    $summary = $document.SelectSingleNode('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]')
    if ($null -eq $summary -or $summary.GetAttribute('outcome') -notin @('Completed', 'Passed')) {
        $problems.Add('The TRX does not report a completed successful run.')
    }

    $passed = 0
    $knownSkips = 0
    foreach ($result in $results) {
        $name = $result.GetAttribute('testName')
        $outcome = $result.GetAttribute('outcome')
        if ($outcome -eq 'Passed') {
            $passed++
            continue
        }

        $reason = $result.SelectSingleNode('*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="Message"]')
        if ($outcome -eq 'NotExecuted' -and $approvedSkips -ccontains $name -and $null -ne $reason -and
            $reason.InnerText.Contains('Disabled for a known Gateway V2 service bug: the proxy rewrites backend EPK filters.')) {
            $knownSkips++
            Write-Host "Approved Gateway V2 service skip: $name"
        }
        else {
            $problems.Add("Unexpected query-routing outcome: $name [$outcome]. See the TRX.")
        }
    }

    Write-Host "Query routing ${Mode}: total=$($results.Count), passed=$passed, approved-service-skips=$knownSkips, exit-code=$testExitCode."
    if ($problems.Count -ne 0) {
        throw ($problems -join [Environment]::NewLine)
    }
}
finally {
    [Environment]::SetEnvironmentVariable('AZURE_COSMOS_QUERY_ROUTING_TEST_MODE', $originalMode)
    [Environment]::SetEnvironmentVariable('AZURE_COSMOS_QUERY_ROUTING_REQUIRED', $originalRequired)
}

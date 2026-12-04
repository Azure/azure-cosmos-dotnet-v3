#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('emulator', 'live')]
    [string] $Mode,

    [Parameter(Mandatory)]
    [string] $ResultsDirectory
)

$ErrorActionPreference = 'Stop'
$trxFiles = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File)
if ($trxFiles.Count -ne 1) {
    throw "Expected one current query-routing TRX, found $($trxFiles.Count)."
}
$trxPath = $trxFiles[0].FullName
$expected = [Collections.Generic.List[string]]::new()
$approvedSkips = @()

if ($Mode -eq 'emulator') {
    foreach ($compute in @('False', 'True')) {
        foreach ($transport in @(0, 1)) {
            foreach ($gatewayPlan in @('False', 'True')) {
                $expected.Add("ScopedQueriesAndContinuationAsync ($compute,$transport,$gatewayPlan)")
            }
        }
    }
}
else {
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

Write-Host "Query routing ${Mode}: total=$($results.Count), passed=$passed, approved-service-skips=$knownSkips."
if ($problems.Count -ne 0) {
    throw ($problems -join [Environment]::NewLine)
}

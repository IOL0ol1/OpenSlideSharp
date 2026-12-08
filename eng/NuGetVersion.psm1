#requires -Version 5.1
# NuGet version parsing and ordering, shared by Get-ReleaseVersion.ps1 and Find-UpstreamUpdate.ps1, plus the web request
# and text file helpers the eng scripts share.
# Everything here must also run on Windows PowerShell 5.1: no PowerShell 7 syntax (ternary, ??, -SkipHttpErrorCheck,
# -AsArray, -AsHashtable) and no .NET Core-only APIs.
Set-StrictMode -Version Latest

# Windows PowerShell 5.1 negotiates TLS 1.0 by default, which GitHub and nuget.org refuse.
if ($PSVersionTable.PSVersion.Major -lt 6) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}

function ConvertTo-NuGetVersion {
    <# Parses 1-4 numeric segments with an optional -prerelease and +metadata. Missing segments count as 0. #>
    [CmdletBinding()]
    param([Parameter(Mandatory, Position = 0)][string]$Version)
    if ($Version -notmatch '^(\d+(?:\.\d+){0,3})(?:-([0-9A-Za-z.-]+))?(?:\+([0-9A-Za-z.-]+))?$') {
        throw "Not a NuGet version: '$Version'."
    }
    $numbers = [bigint[]]@($Matches[1] -split '\.')
    while ($numbers.Count -lt 4) { $numbers += [bigint]0 }
    $pre = if ($Matches.ContainsKey(2)) { $Matches[2] } else { '' }
    $meta = if ($Matches.ContainsKey(3)) { $Matches[3] } else { '' }
    $labels = [string[]]@()
    if ($pre) { $labels = [string[]]($pre -split '\.') }
    [pscustomobject]@{
        Numbers    = $numbers
        Prerelease = $pre
        Labels     = $labels
        Metadata   = $meta
        Original   = $Version
    }
}

function Compare-NuGetVersion {
    <# Returns -1, 0 or 1. Metadata after '+' is ignored; prerelease labels compare per NuGet/SemVer 2. #>
    [CmdletBinding()]
    param([Parameter(Mandatory, Position = 0)][string]$A, [Parameter(Mandatory, Position = 1)][string]$B)
    $x = ConvertTo-NuGetVersion $A
    $y = ConvertTo-NuGetVersion $B
    for ($i = 0; $i -lt 4; $i++) {
        $c = $x.Numbers[$i].CompareTo($y.Numbers[$i])
        if ($c -ne 0) { return [Math]::Sign($c) }
    }
    $xHas = $x.Labels.Count -gt 0
    $yHas = $y.Labels.Count -gt 0
    if (-not $xHas -and -not $yHas) { return 0 }
    if (-not $xHas) { return 1 }   # a release is higher than its prereleases
    if (-not $yHas) { return -1 }
    $n = [Math]::Min($x.Labels.Count, $y.Labels.Count)
    for ($i = 0; $i -lt $n; $i++) {
        $p = $x.Labels[$i]; $q = $y.Labels[$i]
        $pNum = $p -match '^\d+$'; $qNum = $q -match '^\d+$'
        if ($pNum -and $qNum) { $c = ([bigint]$p).CompareTo([bigint]$q) }
        elseif ($pNum) { $c = -1 }   # numeric segments are lower than alphanumeric ones
        elseif ($qNum) { $c = 1 }
        else { $c = [string]::Compare($p, $q, [StringComparison]::OrdinalIgnoreCase) }
        if ($c -ne 0) { return [Math]::Sign($c) }
    }
    [Math]::Sign($x.Labels.Count - $y.Labels.Count)   # fewer segments is lower
}

function Get-MaxNuGetVersion {
    <# The highest of the given versions, or $null for an empty list. #>
    [CmdletBinding()]
    param([string[]]$Versions)
    $max = $null
    foreach ($v in @($Versions)) {
        if ([string]::IsNullOrWhiteSpace($v)) { continue }
        if ($null -eq $max -or (Compare-NuGetVersion $v $max) -gt 0) { $max = $v }
    }
    $max
}

function Set-TextFile {
    <# Writes a text file as UTF-8 without BOM, on 5.1 and 7 alike (-Encoding utf8NoBOM exists from 6.0 only, and 5.1's
       utf8 writes a BOM). #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path, [AllowNull()][string]$Value = '')
    $full = $PSCmdlet.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    [IO.File]::WriteAllText($full, [string]$Value, [Text.UTF8Encoding]::new($false))
}

function Add-TextFile {
    <# Appends text to a file as UTF-8 without BOM. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path, [AllowNull()][string]$Value = '')
    $full = $PSCmdlet.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    [IO.File]::AppendAllText($full, [string]$Value, [Text.UTF8Encoding]::new($false))
}

function ConvertTo-TextContent {
    <# -Invoke-WebRequest's Content as a string; it is bytes when the response could not be decoded as text. #>
    param($Content)
    if ($null -eq $Content) { return '' }
    if ($Content -is [byte[]]) { return [Text.Encoding]::UTF8.GetString($Content) }
    "$Content"
}

function Invoke-HttpRequest {
    <# Invoke-WebRequest that returns the HTTP status instead of throwing on it: StatusCode, Content (text), Headers.
       -SkipHttpErrorCheck exists from 6.0 only, so on 5.1 the error response is read from the exception instead. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Uri,
        [string]$Method = 'GET',
        [hashtable]$Headers,
        $Body,
        [string]$ContentType,
        [string]$OutFile
    )
    $params = @{ Uri = $Uri; Method = $Method; UseBasicParsing = $true }
    if ($Headers) { $params.Headers = $Headers }
    if ($null -ne $Body) {
        $params.Body = $Body
        $params.ContentType = if ($ContentType) { $ContentType } else { 'application/json; charset=utf-8' }
    }
    if ($OutFile) { $params.OutFile = $OutFile; $params.PassThru = $true }
    if ($PSVersionTable.PSVersion.Major -ge 6) { $params.SkipHttpErrorCheck = $true }
    try {
        $r = Invoke-WebRequest @params
        [pscustomobject]@{ StatusCode = [int]$r.StatusCode; Content = ConvertTo-TextContent $r.Content; Headers = $r.Headers }
    }
    catch {
        $response = $null
        if ($_.Exception.PSObject.Properties['Response']) { $response = $_.Exception.Response }
        if ($null -eq $response) { throw }
        $content = ''
        try {
            $stream = $response.GetResponseStream()
            if ($stream) {
                $reader = [IO.StreamReader]::new($stream)
                try { $content = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
        }
        catch { }
        [pscustomobject]@{ StatusCode = [int]$response.StatusCode; Content = $content; Headers = $response.Headers }
    }
}

function Get-HostArchitecture {
    <# The machine's architecture, named the way the eng scripts compare it: X64, Arm64, X86, or the raw value.
       Windows reads ProcessorArchitecture: System.Runtime.InteropServices.RuntimeInformation is a facade assembly that
       Windows PowerShell 5.1 cannot always resolve (its OSArchitecture then reads as $null), and a 32-bit host must still
       report the OS architecture, which PROCESSOR_ARCHITEW6432 does. #>
    [CmdletBinding()]
    param([bool]$OnWindows)
    if (-not $OnWindows) {
        # Not reached on Windows: there the answer comes from the environment. A shadowed facade assembly can leave the
        # property unreadable, so it is checked rather than assumed.
        $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        if ($null -eq $architecture) { return 'unknown' }
        return "$architecture"
    }
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    if (-not $arch) { return 'unknown' }
    if ($arch -eq 'AMD64') { return 'X64' }
    if ($arch -eq 'ARM64') { return 'Arm64' }
    if ($arch -eq 'x86') { return 'X86' }
    "$arch"
}

function Invoke-CapturedCommand {
    <# Runs a native command and returns its Output (stdout and stderr as text) and ExitCode. On 5.1 a native command's
       stderr becomes an error record, which $ErrorActionPreference = 'Stop' turns into an exception, so the preference
       is relaxed around the call. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Exe, [string[]]$Arguments = @())
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Exe @Arguments 2>&1 | Out-String
        $exitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    [pscustomobject]@{ Output = $output; ExitCode = $exitCode }
}

function Invoke-WebRequestWithRetry {
    <# Invoke-HttpRequest (which returns the status instead of throwing, so the caller checks it) that retries HTTP
       500/502/503/504 and connection or timeout errors. Total attempts = $DelaySeconds.Count + 1 (default 3, waiting 5 s
       then 15 s); each retry logs a warning with the reason. Any other status, 4xx included, is returned at once. After
       the last attempt the last response is returned (or the last error rethrown).
       -Send (takes the request parameter hashtable) and -Sleep (takes seconds) exist so self-tests need neither network
       nor waiting. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Uri,
        [hashtable]$Headers,
        [string]$OutFile,
        [int[]]$DelaySeconds = @(5, 15),
        [scriptblock]$Send = { param($Params) Invoke-HttpRequest @Params },
        [scriptblock]$Sleep = { param($Seconds) Start-Sleep -Seconds $Seconds }
    )
    $params = @{ Uri = $Uri }
    if ($Headers) { $params.Headers = $Headers }
    if ($OutFile) { $params.OutFile = $OutFile }
    $attempts = $DelaySeconds.Count + 1
    for ($attempt = 1; ; $attempt++) {
        $response = $null; $failure = $null
        try { $response = & $Send $params } catch { $failure = $_ }
        $reason = if ($failure) { "connection error: $($failure.Exception.Message)" }
                  elseif ([int]$response.StatusCode -in 500, 502, 503, 504) { "HTTP $([int]$response.StatusCode)" }
                  else { return $response }
        if ($attempt -ge $attempts) {
            if ($failure) { throw $failure }
            return $response
        }
        $delay = $DelaySeconds[$attempt - 1]
        Write-Warning "GET $Uri failed ($reason); attempt $attempt of $attempts, retrying in $delay s."
        & $Sleep $delay
    }
}

function Get-PublishedNuGetVersions {
    <# All versions of a package on nuget.org (flat container, lower-case ids and versions). 404, any other non-200 status and an empty list are errors. #>
    [CmdletBinding()]
    param([string]$PackageId = 'openslidesharp', [scriptblock]$Send, [scriptblock]$Sleep)
    $url = "https://api.nuget.org/v3-flatcontainer/$($PackageId.ToLowerInvariant())/index.json"
    $retry = @{}
    if ($Send) { $retry.Send = $Send }
    if ($Sleep) { $retry.Sleep = $Sleep }
    $r = Invoke-WebRequestWithRetry -Uri $url -Headers @{ 'User-Agent' = 'OpenSlideSharp-release' } @retry
    if ($r.StatusCode -ne 200) { throw "GET $url returned HTTP $($r.StatusCode)." }
    $json = $r.Content | ConvertFrom-Json
    if ($null -eq $json -or -not ($json.PSObject.Properties.Name -contains 'versions')) { throw "GET $url returned no 'versions' list." }
    Assert-PublishedNuGetVersions ([string[]]@($json.versions)) $PackageId
}

function Assert-PublishedNuGetVersions {
    <# The package is known to exist on nuget.org, so an empty list means a broken fetch, not "nothing published". #>
    [CmdletBinding()]
    param([string[]]$Versions, [string]$PackageId = 'openslidesharp')
    if (@($Versions | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -eq 0) {
        throw "nuget.org returned no published versions for $PackageId, which is known to exist; refusing to continue without the monotonic check."
    }
    [string[]]@($Versions)
}

Export-ModuleMember -Function ConvertTo-NuGetVersion, Compare-NuGetVersion, Get-MaxNuGetVersion, Invoke-WebRequestWithRetry, Get-PublishedNuGetVersions, Assert-PublishedNuGetVersions, Invoke-HttpRequest, Invoke-CapturedCommand, Get-HostArchitecture, Set-TextFile, Add-TextFile

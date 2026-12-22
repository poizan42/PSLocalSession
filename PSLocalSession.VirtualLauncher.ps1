#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TargetIdentity,
    [Parameter(Mandatory)][string]$PowerShellPath,
    [Parameter(Mandatory)][string]$BootstrapScriptPath,
    [Parameter(Mandatory)][string]$PipeName,
    [Parameter(Mandatory)][string]$ControlPipeName,
    [Parameter(Mandatory)][string]$CallerSid,
    [Parameter(Mandatory)][int]$ConnectTimeoutSeconds,
    [Parameter(Mandatory)][int]$CallerIsDesktop,
    [switch]$NoProfile
)

$ErrorActionPreference = 'Stop'
$pipeName = $PipeName
$controlPipe = $ControlPipeName
$callerSid = $CallerSid
$connectTimeoutSeconds = $ConnectTimeoutSeconds
$callerIsDesktop = $CallerIsDesktop -eq 1

function Send-LauncherMessage {
    param([string]$Text)

    try {
        $client = [System.IO.Pipes.NamedPipeClientStream]::new(
            '.', $controlPipe, [System.IO.Pipes.PipeDirection]::Out)
        try {
            $client.Connect(10000)
            $writer = [System.IO.StreamWriter]::new($client, [System.Text.UTF8Encoding]::new($false))
            $writer.WriteLine(($Text -replace "`r?`n", ' '))
            $writer.Flush()
            $client.WaitForPipeDrain()
        }
        finally {
            $client.Dispose()
        }
    }
    catch {
        # The caller may already have gone away; there is nowhere useful to report that.
    }
}

function ConvertTo-QuotedArgument {
    param([string]$Argument)

    if ($Argument -ne '' -and $Argument -notmatch '[\s"]') { return $Argument }

    $builder = [System.Text.StringBuilder]::new()
    [void]$builder.Append('"')
    $backslashes = 0
    foreach ($ch in $Argument.ToCharArray()) {
        if ($ch -eq '\') {
            $backslashes++
            continue
        }
        if ($ch -eq '"') {
            [void]$builder.Append([char]'\', $backslashes * 2 + 1)
            [void]$builder.Append('"')
        }
        else {
            [void]$builder.Append([char]'\', $backslashes)
            [void]$builder.Append($ch)
        }
        $backslashes = 0
    }
    [void]$builder.Append([char]'\', $backslashes * 2)
    [void]$builder.Append('"')
    return $builder.ToString()
}

function Join-Arguments {
    param([string[]]$ArgumentList)

    if (-not $ArgumentList) { return '' }
    return (($ArgumentList | ForEach-Object {
        ConvertTo-QuotedArgument -Argument $_
    }) -join ' ')
}

try {
    $helperPath = Join-Path $PSScriptRoot 'PSLocalSession.VirtualLaunch.cs'
    if (-not (Test-Path -LiteralPath $helperPath -PathType Leaf)) {
        throw "The virtual account helper '$helperPath' was not found."
    }
    Add-Type -Path $helperPath -ErrorAction Stop

    $arguments = [System.Collections.Generic.List[string]]::new()
    $arguments.Add('-NoLogo')
    $arguments.Add('-NonInteractive')
    if ($NoProfile) { $arguments.Add('-NoProfile') }
    $arguments.Add('-ExecutionPolicy')
    $arguments.Add('Bypass')
    $arguments.Add('-File')
    $arguments.Add($BootstrapScriptPath)
    $arguments.Add('-PipeName')
    $arguments.Add($pipeName)
    $arguments.Add('-ControlPipeName')
    $arguments.Add($controlPipe)
    $arguments.Add('-CallerSid')
    $arguments.Add($callerSid)
    $arguments.Add('-ConnectTimeoutSeconds')
    $arguments.Add([string]$connectTimeoutSeconds)
    $arguments.Add('-CallerIsDesktop')
    $arguments.Add($(if ($callerIsDesktop) { '1' } else { '0' }))

    $quotedExecutable = ConvertTo-QuotedArgument -Argument $PowerShellPath
    $joinedArguments = Join-Arguments -ArgumentList $arguments.ToArray()
    $commandLine = '{0} {1}' -f $quotedExecutable, $joinedArguments
    $workingDirectory = [System.IO.Path]::Combine($env:SystemRoot, 'System32')

    $exitCode = [PSLocalSession.VirtualLaunch]::Run(
        $TargetIdentity, $commandLine, $workingDirectory)
    exit $exitCode
}
catch {
    Send-LauncherMessage ('ERROR {0}' -f $_.Exception.GetBaseException().Message)
    exit 1
}

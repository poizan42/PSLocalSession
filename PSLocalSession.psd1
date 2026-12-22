@{
    RootModule           = 'PSLocalSession.psm1'
    ModuleVersion        = '0.1.0'
    GUID                 = '355975f9-7008-43f4-ad07-d3e0486b0142'
    Author               = 'Kasper Fabæch Brandt'
    Copyright            = '(c) 2026 Kasper Fabæch Brandt'
    Description          = 'Starts PowerShell as another local user, built-in service account, or Windows virtual account and returns a PSSession connected over a local named pipe.'
    PowerShellVersion    = '5.1'
    CompatiblePSEditions = @('Desktop', 'Core')
    FileList             = @(
        'PSLocalSession.psm1'
        'PSLocalSession.Bootstrap.ps1'
        'PSLocalSession.VirtualLauncher.ps1'
        'PSLocalSession.VirtualLaunch.cs'
        'PSLocalSession.PipeServer.Core.cs'
        'PSLocalSession.PipeServer.Desktop.cs'
        'PSLocalSession.AccessCheck.cs'
    )
    FunctionsToExport    = @('New-LocalPSSession')
    CmdletsToExport      = @()
    VariablesToExport    = @()
    AliasesToExport      = @()
    PrivateData          = @{
        PSData = @{
            Tags       = @('PSSession', 'Remoting', 'NamedPipe', 'Windows', 'RunAs', 'Su')
            LicenseUri = 'https://github.com/poizan42/PSLocalSession/blob/main/LICENSE'
        }
    }
}

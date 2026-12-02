#Requires -Version 7.6
[CmdletBinding()]
param(
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$outputDirectory = Join-Path $repositoryRoot "tool\source\LTRTool\bin\$Configuration\net10.0"
foreach ($assembly in @('Azure.Core.dll', 'Azure.Identity.dll', 'Lab.Common.dll', 'LTRTool.dll')) {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $outputDirectory $assembly))
}
$runbookPath = Join-Path $repositoryRoot 'automation\Export-CosmosLTR.ps1'
$originalModulePath = $env:PSModulePath
$env:PSModulePath = (Join-Path $repositoryRoot 'automation') +
    [IO.Path]::PathSeparator + $env:PSModulePath

try {
    Describe 'Backup working-directory configuration' {
        function Write-TestConfiguration {
            param([hashtable] $Backup = @{})

            $configuration = @{
                CloudName = 'AzureChinaCloud'
                Storage = @{
                    BlobEndpoint = 'https://teststorage.blob.core.chinacloudapi.cn/'
                }
                Backup = $Backup
            }
            $configuration | ConvertTo-Json -Depth 5 |
                Set-Content -LiteralPath (Join-Path $TestDrive 'config.json')
        }

        function Get-CapturedWorkingDirectory {
            $arguments = Get-Content -LiteralPath (Join-Path $TestDrive 'arguments.json') -Raw |
                ConvertFrom-Json
            $index = [Array]::IndexOf([string[]] $arguments, '--working-directory')
            if ($index -lt 0) {
                throw 'The worker did not pass a working directory to LTRTool.'
            }
            return $arguments[$index + 1]
        }

        function Get-CapturedLogLevel {
            $arguments = Get-Content -LiteralPath (Join-Path $TestDrive 'arguments.json') -Raw |
                ConvertFrom-Json
            $index = [Array]::IndexOf([string[]] $arguments, '--log-level')
            if ($index -lt 0) {
                throw 'The worker did not pass a log level to LTRTool.'
            }
            return $arguments[$index + 1]
        }

        BeforeEach {
            $script:originalWorkingDirectory = [Environment]::GetEnvironmentVariable(
                'COSMOS_LTR_WORKING_DIRECTORY')
            [Environment]::SetEnvironmentVariable(
                'COSMOS_LTR_WORKING_DIRECTORY', [NullString]::Value)
            $workerArguments = @{
                ConfigurationPath = Join-Path $TestDrive 'config.json'
                DotNetPath = (Get-Process -Id $PID).Path
                ApplicationPath = Join-Path $TestDrive 'Capture-Arguments.ps1'
            }
            @'
[IO.File]::WriteAllText(
    (Join-Path $PSScriptRoot 'arguments.json'),
    (ConvertTo-Json -InputObject $args -Compress))
'@ | Set-Content -LiteralPath $workerArguments.ApplicationPath
        }

        AfterEach {
            if ($null -eq $script:originalWorkingDirectory) {
                [Environment]::SetEnvironmentVariable(
                    'COSMOS_LTR_WORKING_DIRECTORY', [NullString]::Value)
            }
            else {
                [Environment]::SetEnvironmentVariable(
                    'COSMOS_LTR_WORKING_DIRECTORY', $script:originalWorkingDirectory)
            }
        }

        It 'loads the staging directory from JSON, including paths with spaces' {
            $directory = Join-Path $TestDrive 'data disk\staging'
            Write-TestConfiguration -Backup @{ workingDirectory = $directory }
            $configuration = [CosmosLab.Common.LtrConfiguration]::Load(
                $workerArguments.ConfigurationPath)
            $options = [CosmosLab.LTRTool.LtrOptions]::Parse(@('export'))

            $options.ResolveWorkingDirectory($configuration) | Should Be $directory
        }

        It 'lets explicit CLI and environment values override the JSON directory' {
            Write-TestConfiguration -Backup @{ workingDirectory = '/configured-staging' }
            $configuration = [CosmosLab.Common.LtrConfiguration]::Load(
                $workerArguments.ConfigurationPath)
            $env:COSMOS_LTR_WORKING_DIRECTORY = '/environment-staging'
            $options = [CosmosLab.LTRTool.LtrOptions]::Parse(@('export'))
            $options.ResolveWorkingDirectory($configuration) | Should Be '/environment-staging'

            $options = [CosmosLab.LTRTool.LtrOptions]::Parse(
                @('export', '--working-directory', '/explicit-staging'))
            $options.ResolveWorkingDirectory($configuration) | Should Be '/explicit-staging'
        }

        It 'retains the direct-tool default when the JSON setting is absent or null' {
            foreach ($backup in @(@{}, @{ workingDirectory = $null })) {
                Write-TestConfiguration -Backup $backup
                $configuration = [CosmosLab.Common.LtrConfiguration]::Load(
                    $workerArguments.ConfigurationPath)
                $options = [CosmosLab.LTRTool.LtrOptions]::Parse(@('export'))

                $options.ResolveWorkingDirectory($configuration) |
                    Should Be (Join-Path ([IO.Path]::GetTempPath()) 'cosmos-ltr')
            }
        }

        It 'rejects empty or whitespace-only JSON directories' {
            foreach ($directory in @('', '   ')) {
                Write-TestConfiguration -Backup @{ workingDirectory = $directory }
                try {
                    [CosmosLab.Common.LtrConfiguration]::Load($workerArguments.ConfigurationPath)
                    throw 'The blank JSON directory was unexpectedly accepted.'
                }
                catch [System.Management.Automation.MethodInvocationException] {
                    if ($_.Exception.InnerException -isnot [ArgumentException]) {
                        throw
                    }
                    $_.Exception.InnerException.Message | Should Match 'workingDirectory'
                }
            }
        }

        It 'passes a case-insensitive JSON setting through the Runbook without a default override' {
            $directory = Join-Path $TestDrive 'worker data\staging'
            Write-TestConfiguration -Backup @{ WorkingDirectory = $directory }

            & $runbookPath @workerArguments | Out-Null

            Get-CapturedWorkingDirectory | Should Be $directory
        }

        It 'lets job parameters and OptionsJson override the configured worker directory' {
            Write-TestConfiguration -Backup @{ workingDirectory = '/configured-staging' }
            & $runbookPath @workerArguments -WorkingDirectory '/parameter-staging' | Out-Null
            Get-CapturedWorkingDirectory | Should Be '/parameter-staging'

            & $runbookPath @workerArguments `
                -OptionsJson '{"WorkingDirectory":"/options-staging"}' | Out-Null
            Get-CapturedWorkingDirectory | Should Be '/options-staging'
        }

        It 'lets the worker environment override JSON when no job directory is supplied' {
            Write-TestConfiguration -Backup @{ workingDirectory = '/configured-staging' }
            $env:COSMOS_LTR_WORKING_DIRECTORY = '/environment-staging'

            & $runbookPath @workerArguments | Out-Null

            Get-CapturedWorkingDirectory | Should Be '/environment-staging'
        }

        It 'retains the legacy Runbook default when no directory is configured' {
            Write-TestConfiguration

            & $runbookPath @workerArguments | Out-Null

            Get-CapturedWorkingDirectory | Should Be '/var/tmp/cosmos-ltr'
        }

        It 'uses detailed logging by default and forwards an explicit override' {
            Write-TestConfiguration

            & $runbookPath @workerArguments | Out-Null
            Get-CapturedLogLevel | Should Be 'Verbose'

            & $runbookPath @workerArguments -LogLevel Warning | Out-Null
            Get-CapturedLogLevel | Should Be 'Warning'
        }
    }
}
finally {
    $env:PSModulePath = $originalModulePath
}

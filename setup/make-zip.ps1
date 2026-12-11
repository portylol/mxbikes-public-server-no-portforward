# Zips a folder with forward-slash entry names (PowerShell 5's Compress-Archive writes backslashes, which some unzip tools mishandle).
param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Zip)
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$Source = (Resolve-Path $Source).Path.TrimEnd('\')
if (Test-Path $Zip) { Remove-Item $Zip -Force }
$fs = [System.IO.File]::Open($Zip, 'CreateNew')
$za = New-Object System.IO.Compression.ZipArchive $fs, ([System.IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem -LiteralPath $Source -Recurse -File | ForEach-Object {
        $name = $_.FullName.Substring($Source.Length + 1).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $_.FullName, $name, 'Optimal') | Out-Null
    }
} finally { $za.Dispose(); $fs.Dispose() }
Write-Host "Zipped $Zip"

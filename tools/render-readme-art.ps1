# Rebuild the README's cover and section strips on Windows: tools/render-readme-art.mjs writes one page per picture,
# Microsoft Edge photographs each page at twice its size, and the copy in docs/assets is saved as a JPEG.
#   pwsh -File tools/render-readme-art.ps1
Add-Type -AssemblyName System.Drawing
$assets = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../docs/assets'))
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("ro3emu-readme-art-" + [System.Guid]::NewGuid().ToString('N'))
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge was not found.' }

node (Join-Path $PSScriptRoot 'render-readme-art.mjs') $work
if ($LASTEXITCODE -ne 0) { throw 'render-readme-art.mjs failed.' }

$jpeg = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$quality = [System.Drawing.Imaging.EncoderParameters]::new(1)
$quality.Param[0] = [System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality, [long]86)
try {
    foreach ($page in Get-ChildItem (Join-Path $work '*.html')) {
        $height = if ($page.BaseName -eq 'cover') { 448 } else { 220 }
        $png = Join-Path $work ($page.BaseName + '.png')
        $arguments = @('--headless=new', '--disable-gpu', '--no-first-run', '--hide-scrollbars', "--user-data-dir=$work\profile",
            '--force-device-scale-factor=2', "--window-size=1280,$height", "--screenshot=$png", ([System.Uri]$page.FullName).AbsoluteUri)
        Start-Process -FilePath $edge -ArgumentList $arguments -Wait
        if (-not (Test-Path $png)) { throw "Edge did not write $png." }
        $bitmap = [System.Drawing.Bitmap]::new($png)
        try { $bitmap.Save((Join-Path $assets ($page.BaseName + '.jpg')), $jpeg, $quality) }
        finally { $bitmap.Dispose() }
        Write-Output "Rendered docs/assets/$($page.BaseName).jpg"
    }
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

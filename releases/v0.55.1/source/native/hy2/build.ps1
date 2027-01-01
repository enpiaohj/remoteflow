$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$outDir = Join-Path $root 'win-x64'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
    $localGo = Join-Path $env:LOCALAPPDATA 'Programs\go\bin'
    if (Test-Path (Join-Path $localGo 'go.exe')) {
        $env:PATH = "$localGo;$env:PATH"
    } else {
        throw "未找到 go 工具链，请先安装 Go。"
    }
}

Push-Location $root
try {
    Write-Host "==> go mod tidy"
    go mod tidy
    if ($LASTEXITCODE -ne 0) { throw "go mod tidy 失败" }

    Write-Host "==> go test ./..."
    go test -v ./...
    if ($LASTEXITCODE -ne 0) { throw "go test 失败" }

    $tmpExe = Join-Path $env:TEMP ("remoteflow-hy2-" + [guid]::NewGuid().ToString("N") + ".exe")
    try {
        Write-Host "==> go build (windows/amd64, CGO_ENABLED=0, -trimpath)"
        $env:CGO_ENABLED = '0'
        $env:GOOS = 'windows'
        $env:GOARCH = 'amd64'
        go build -trimpath -buildvcs=false -ldflags="-s -w" -o $tmpExe .
        if ($LASTEXITCODE -ne 0) { throw "go build 失败" }

        $exeBytes = [System.IO.File]::ReadAllBytes($tmpExe)
        $exeHash = (Get-FileHash -Path $tmpExe -Algorithm SHA256).Hash
        $exeLen = $exeBytes.Length

        $gzPath = Join-Path $outDir 'remoteflow-hy2.exe.gz'
        $ms = [System.IO.MemoryStream]::new()
        try {
            $gz = [System.IO.Compression.GZipStream]::new($ms, [System.IO.Compression.CompressionLevel]::SmallestSize, $true)
            try {
                $gz.Write($exeBytes, 0, $exeBytes.Length)
            } finally {
                $gz.Dispose()
            }
            $gzBytes = $ms.ToArray()
            # 固定 gzip 头 mtime=0、OS=0xFF，确保跨机器一致。
            $gzBytes[4] = 0; $gzBytes[5] = 0; $gzBytes[6] = 0; $gzBytes[7] = 0
            $gzBytes[9] = 0xFF
            [System.IO.File]::WriteAllBytes($gzPath, $gzBytes)
        } finally {
            $ms.Dispose()
        }

        $gzHash = (Get-FileHash -Path $gzPath -Algorithm SHA256).Hash
        $gzLen = (Get-Item $gzPath).Length

        Write-Host ""
        Write-Host "Build succeeded!"
        Write-Host ("  Go:        {0}" -f (go version))
        Write-Host ("  EXE bytes: {0}" -f $exeLen)
        Write-Host ("  EXE SHA256: {0}" -f $exeHash)
        Write-Host ("  GZ bytes:  {0}" -f $gzLen)
        Write-Host ("  GZ SHA256:  {0}" -f $gzHash)
    } finally {
        if (Test-Path $tmpExe) { Remove-Item -Force $tmpExe }
    }
} finally {
    Pop-Location
}

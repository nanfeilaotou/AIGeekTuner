#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$CheckDesktop,
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../artifacts')
)

# 构建到新目录，绝不将旧压缩包、测试配置或运行数据混进发布包。
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'AIGeekTuner/AIGeekTuner.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw '无法识别桌面版本号。' }
$name = "AIGeekTuner-$version-win-x64"
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot, $PWD.Path)
$out = Join-Path $OutputRoot 'release'
$publish = Join-Path $OutputRoot 'publish'
$target = Join-Path $publish $name
$zip = Join-Path $out "$name.zip"
foreach ($file in @($target, $zip, "$zip.sha256")) {
    if (Test-Path -LiteralPath $file) { throw "输出已存在，请先妥善保存旧产物。$file" }
}
$null = New-Item -ItemType Directory -Path $target
$null = [IO.Directory]::CreateDirectory($out)
dotnet publish $project -c Release -p:PublishProfile=win-x64-self-contained -o $target

# 从本次还原结果与发布清单生成依赖索引，避免手填机器路径、缓存名或版本。
$packages = Get-Content (Join-Path $target 'AIGeekTuner.deps.json') -Raw | ConvertFrom-Json -AsHashtable
$roots = (Get-Content (Join-Path $root 'AIGeekTuner/obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable).packageFolders.Keys
$notices = New-Item -ItemType Directory -Path (Join-Path $target 'Notices')
$lines = @("# Third-party packages", "", "Package versions in this local Windows build. See linked distribution and source pages for details.", "")
$platform = $packages.targets[$packages.runtimeTarget.name]
$noticeFiles = @{}
foreach ($key in ($packages.libraries.Keys | Sort-Object)) {
    if (-not $platform.Contains($key) -or $platform[$key].Count -eq 0) { continue }
    if ($packages.libraries[$key].type -eq 'project') { continue }
    $package = $key -replace '^runtimepack\.', ''
    if ($package -notmatch '^[\w.-]+/[\w.-]+$') { throw '依赖项名称异常。' }
    $path = $roots | ForEach-Object { Join-Path $_ $package } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    $lines += "- [$package](https://www.nuget.org/packages/$package)"
    if (-not $path) { continue }
    $spec = Get-ChildItem -LiteralPath $path -Filter '*.nuspec' -File | Select-Object -First 1
    if ($spec) {
        $meta = ([xml](Get-Content -LiteralPath $spec.FullName -Raw)).package.metadata
        if ($meta.license.type -eq 'expression') {
            $license = $meta.license.InnerText
            $lines[-1] += " · [$license](https://licenses.nuget.org/$license)"
        }
        if ($meta.projectUrl -match '^https://github.com/[\w.-]+/[\w.-]+/?$') {
            $lines[-1] += " · [Project]($($meta.projectUrl))"
        }
    }
    foreach ($item in Get-ChildItem -LiteralPath $path -File) {
        if ($item.Name -match '^(LICENSE|THIRD-PARTY-NOTICES|NOTICE)(\.txt|\.md)?$') {
            $hash = (Get-FileHash -LiteralPath $item.FullName).Hash
            if (-not $noticeFiles.ContainsKey($hash)) {
                $notice = ($package -replace '/', '-') + '-' + $item.Name
                Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $notices.FullName $notice)
                $noticeFiles[$hash] = $notice
            }
            $lines[-1] += " · [Notice]($($noticeFiles[$hash]))"
        }
    }
}
$lines | Set-Content -LiteralPath (Join-Path $notices.FullName 'PACKAGES.md') -Encoding utf8
$contents = Get-ChildItem -LiteralPath $target -Recurse -File -Force
$unexpected = $contents | Where-Object {
    $_.Name -match '^(settings|credentials|ai-providers|analysis|incidents|session)\.json$|\.(sqlite3?|db)(-wal|-shm|-journal)?$|\.(env|pdb|cs|log|wav|tmp)$'
}
if ($unexpected) { throw '发布目录中存在调试文件或本地数据。' }
foreach ($file in 'AIGeekTuner.exe','coreclr.dll','e_sqlite3.dll','PresentationFramework.dll','RELEASE.md','README.md') {
    if (-not (Test-Path -LiteralPath (Join-Path $target $file))) { throw "缺少 $file" }
}
if ($CheckDesktop) { & (Join-Path $PSScriptRoot 'Test-Desktop.ps1') -Executable (Join-Path $target 'AIGeekTuner.exe') }
[IO.Compression.ZipFile]::CreateFromDirectory($target, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne $contents.Count) { throw '压缩包文件数量不一致。' }
    foreach ($file in $contents) {
        $relative = [IO.Path]::GetRelativePath($target, $file.FullName).Replace('\','/')
        $stream = $archive.GetEntry($relative).Open()
        try {
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
            if ($digest -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
                throw "压缩校验失败 $relative"
            }
        } finally { $stream.Dispose() }
    }
} finally { $archive.Dispose() }
$checksum = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$checksum  $name.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
[pscustomobject]@{ Folder = $target; Files = $contents.Count; Package = $zip; SHA256 = $checksum }

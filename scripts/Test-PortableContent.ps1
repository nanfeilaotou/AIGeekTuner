#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)

# 两条发布路径都验证真正交付的文件。仅检查没有 PDB 文件会漏掉 DLL 内的调试路径。
$ErrorActionPreference = 'Stop'
$target = (Get-Item -LiteralPath $Directory).FullName
foreach ($name in 'AIGeekTuner.exe','AIGeekTuner.dll','coreclr.dll','PresentationFramework.dll',
         'e_sqlite3.dll','KnowledgeBase/VIDEO_TDR_FAILURE.json','RELEASE.md','README.md') {
    if (-not (Test-Path -LiteralPath (Join-Path $target $name) -PathType Leaf)) { throw "发布包缺少 $name" }
}
$unexpected = Get-ChildItem -LiteralPath $target -Recurse -File -Force | Where-Object {
    $_.Name -match '^(settings|credentials|ai-providers|analysis|incidents|session)\.json$|\.((?:sqlite3?|db)(?:-wal|-shm|-journal)?|env|pdb|cs|log|wav|tmp)$'
}
if ($unexpected) { throw '发布目录中存在调试文件或本地数据。' }

$stream = [IO.File]::OpenRead((Join-Path $target 'AIGeekTuner.dll'))
$reader = $null
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    foreach ($entry in $reader.ReadDebugDirectory()) {
        if ($entry.Type -eq 'EmbeddedPortablePdb' -or
            ($entry.Type -eq 'CodeView' -and [IO.Path]::IsPathRooted($reader.ReadCodeViewDebugDirectoryData($entry).Path))) {
            throw '主程序集包含调试符号或本机构建路径，请检查发布配置是否与测试共享中间产物。'
        }
    }
} finally {
    if ($reader) { $reader.Dispose() }
    $stream.Dispose()
}

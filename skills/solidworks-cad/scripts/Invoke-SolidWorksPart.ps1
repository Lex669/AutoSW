#Requires -Version 5.1
#Requires -PSEdition Desktop

<#
.SYNOPSIS
    读取设计参数并用 SolidWorks 生成经过几何核验的原生零件。

.PARAMETER DesignPath
    design.json 的路径。零件和 validation.json 写入同一目录。

.PARAMETER ApiDirectory
    SOLIDWORKS 安装目录下的 api\redist。默认使用 Windows 中已注册的 SOLIDWORKS 安装目录。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$DesignPath,

    [string]$ApiDirectory
)

$ErrorActionPreference = 'Stop'

function Confirm-DesignObject {
    param($Value, [string]$Name, [string[]]$Fields)

    if ($Value -isnot [pscustomobject]) {
        throw "$Name 必须是 JSON 对象。"
    }
    foreach ($property in $Value.PSObject.Properties) {
        if ($Fields -cnotcontains $property.Name) {
            throw "$Name 包含未知字段 $($property.Name)。"
        }
    }
}

function Read-PositiveLength {
    param($Value, [string]$Name)

    if ($Value -isnot [int] -and $Value -isnot [long] -and $Value -isnot [double]) {
        throw "$Name 必须是一个以毫米为单位的 JSON 数字。"
    }
    $number = [double]$Value
    if ([double]::IsNaN($number) -or [double]::IsInfinity($number) -or $number -le 0) {
        throw "$Name 必须是有限正数。"
    }
    $number
}

function Write-ValidationReport {
    param([string]$Path, $Report)

    $json = $Report | ConvertTo-Json -Depth 12
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($json + [Environment]::NewLine)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally {
        $stream.Dispose()
    }
}

$designFile = Get-Item -LiteralPath $DesignPath
if ($designFile -isnot [IO.FileInfo]) {
    throw 'DesignPath 必须指向本地 JSON 文件。'
}
$reportPath = Join-Path $designFile.DirectoryName 'validation.json'
$report = [ordered]@{
    schemaVersion = 1
    status = 'failed'
    stage = 'input'
    designPath = $designFile.FullName
}

# 同一 Windows 会话中的多个任务共用 SolidWorks 的活动文档和选项。
$sessionMutex = [Threading.Mutex]::new($false, 'Local\AutoSW.SolidWorksCad')
$ownsMutex = $false
$canWriteReport = $false
try {
    try {
        $ownsMutex = $sessionMutex.WaitOne(0)
    } catch [Threading.AbandonedMutexException] {
        $ownsMutex = $true
    }
    if (-not $ownsMutex) {
        throw '当前会话中已有 AutoSW 任务在运行。'
    }
    if (Test-Path -LiteralPath $reportPath) {
        throw "任务报告已存在，请为本次运行使用新的任务目录。$reportPath"
    }
    $canWriteReport = $true

    # 先校验 JSON 和孔位，再加载 DLL 或连接 SolidWorks。
    $job = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($designFile.FullName))
    Confirm-DesignObject $job 'design.json' @('schemaVersion', 'partName', 'units', 'profile', 'depthMm', 'holes', 'assumptions')
    if ($job.schemaVersion -ne 1 -or $job.units -cne 'mm') {
        throw 'design.json 需要 schemaVersion 为 1 且 units 为 mm。'
    }

    $partName = $job.partName
    if ($partName -isnot [string] -or [string]::IsNullOrWhiteSpace($partName) -or
        $partName.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
        $partName -match '^[ ]|[. ]$|^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)') {
        throw 'partName 必须是有效的 Windows 文件名主体。'
    }
    $outputPath = Join-Path $designFile.DirectoryName "$partName.SLDPRT"
    $report.outputPath = $outputPath
    if (Test-Path -LiteralPath $outputPath) {
        throw "目标零件文件已存在。$outputPath"
    }

    Confirm-DesignObject $job.profile 'profile' @('type', 'diameterMm', 'lengthMm', 'widthMm')
    if ($job.profile.type -isnot [string]) {
        throw 'profile.type 必须是一个字符串。'
    }
    $depth = Read-PositiveLength $job.depthMm 'depthMm'
    $length = 0.0
    $width = 0.0
    $diameter = 0.0
    switch -CaseSensitive ($job.profile.type) {
        'circle' {
            Confirm-DesignObject $job.profile 'profile' @('type', 'diameterMm')
            $diameter = Read-PositiveLength $job.profile.diameterMm 'profile.diameterMm'
        }
        'rectangle' {
            Confirm-DesignObject $job.profile 'profile' @('type', 'lengthMm', 'widthMm')
            $length = Read-PositiveLength $job.profile.lengthMm 'profile.lengthMm'
            $width = Read-PositiveLength $job.profile.widthMm 'profile.widthMm'
        }
        default { throw 'profile.type 可取 circle 或 rectangle。' }
    }

    $hasHoles = $null -ne $job.holes
    if ($hasHoles) {
        if ($job.profile.type -cne 'rectangle') {
            throw '居中四通孔适用于矩形轮廓。'
        }
        Confirm-DesignObject $job.holes 'holes' @('diameterMm', 'pitchXMm', 'pitchYMm')
        $holeDiameter = Read-PositiveLength $job.holes.diameterMm 'holes.diameterMm'
        $pitchX = Read-PositiveLength $job.holes.pitchXMm 'holes.pitchXMm'
        $pitchY = Read-PositiveLength $job.holes.pitchYMm 'holes.pitchYMm'
        if ($holeDiameter -ge $pitchX -or $holeDiameter -ge $pitchY) {
            throw '孔径须小于横向和纵向的孔距，以便四个孔分离。'
        }
        if ($pitchX + $holeDiameter -ge $length -or $pitchY + $holeDiameter -ge $width) {
            throw '孔距加孔径须小于对应的板边长，以便四个孔完整落在板内。'
        }
    }

    $report.stage = 'load-api'
    if (-not [Environment]::Is64BitProcess -or [Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') {
        throw '请使用 64 位 Windows PowerShell 5.1 并指定 -STA。'
    }
    if (-not ('SolidWorksCad.PartBuilder' -as [type])) {
        if (-not $ApiDirectory) {
            $classId = [Microsoft.Win32.Registry]::GetValue('HKEY_CLASSES_ROOT\SldWorks.Application\CLSID', '', $null)
            if ($classId) {
                $serverCommand = [Microsoft.Win32.Registry]::GetValue("HKEY_CLASSES_ROOT\CLSID\$classId\LocalServer32", '', $null)
                if ($serverCommand -match '^\s*"?(.+?\\SLDWORKS\.exe)(?:"|\s|$)') {
                    $ApiDirectory = Join-Path (Split-Path -Parent $Matches[1]) 'api\redist'
                }
            }
            if (-not $ApiDirectory) {
                throw '无法定位 SOLIDWORKS 安装目录。请通过 -ApiDirectory 指定安装目录下的 api\redist。'
            }
        }

        $references = foreach ($name in 'SolidWorks.Interop.sldworks.dll', 'SolidWorks.Interop.swconst.dll') {
            $reference = Join-Path $ApiDirectory $name
            if (-not (Test-Path -LiteralPath $reference -PathType Leaf)) {
                throw "找不到 SOLIDWORKS API 互操作库 ${reference}。请通过 -ApiDirectory 指定安装目录下的 api\redist。"
            }
            (Get-Item -LiteralPath $reference).FullName
        }
        foreach ($reference in $references) {
            [void][Reflection.Assembly]::LoadFrom($reference)
        }
        $sourceFiles = @(
            (Join-Path $PSScriptRoot 'PartBuilder.cs')
            (Join-Path $PSScriptRoot 'PartValidation.cs')
        )
        Add-Type -Path $sourceFiles -ReferencedAssemblies ($references + 'System.Core.dll')
    }

    # PowerShell 负责参数和文件，C# 负责类型明确的 SolidWorks API 调用。
    $design = [SolidWorksCad.PartDesign]::new()
    $design.Profile = $job.profile.type
    $design.DepthMm = $depth
    $design.DiameterMm = $diameter
    $design.LengthMm = $length
    $design.WidthMm = $width
    if ($hasHoles) {
        $design.Holes = [SolidWorksCad.HolePattern]::new()
        $design.Holes.DiameterMm = $holeDiameter
        $design.Holes.PitchXMm = $pitchX
        $design.Holes.PitchYMm = $pitchY
    }

    $report.stage = 'build'
    $report.geometry = [SolidWorksCad.PartBuilder]::Build($design, $outputPath)
    $report.status = 'passed'
    $report.stage = 'complete'
    Write-ValidationReport $reportPath $report
    [pscustomobject]$report
} catch {
    $failure = $_
    $exception = $failure.Exception
    if ($exception -is [System.Management.Automation.MethodInvocationException] -and $exception.InnerException) {
        $exception = $exception.InnerException
    }
    if ($report.status -eq 'passed') {
        $report.stage = 'report'
    } elseif ($exception.Data.Contains('stage')) {
        $report.stage = $exception.Data['stage']
    }
    $report.status = 'failed'
    $report.message = $exception.Message
    if ($canWriteReport) {
        try {
            Write-ValidationReport $reportPath $report
        } catch {
            Write-Warning "无法写入验证报告。$($_.Exception.Message)"
        }
    }
    throw $failure
} finally {
    if ($ownsMutex) {
        $sessionMutex.ReleaseMutex()
    }
    $sessionMutex.Dispose()
}

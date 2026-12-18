# 工作流与设计输入

从零件需求提取尺寸，写入 `design.json`，再由 SOLIDWORKS 建模并核验几何。核验通过后交付可编辑的 `.SLDPRT`、设计输入和核验报告。

## 从需求到参数

1. 提取零件用途、外形、厚度、孔径和孔位。矩形板的四孔由横纵孔距定义，孔心位于板中心的 `±pitchXMm/2` 和 `±pitchYMm/2` 处。其它定位方式需要先转成这些已明确的参数。
2. 用默认零件模板的首个基准面建立居中草图。外形草图、主体拉伸、孔位草图和贯穿切除使用独立特征。模板定义基准和默认文档属性。
3. 检查所有长度是有限正数。四孔模型要求孔径小于两个方向的孔距，同时要求孔距加孔径小于对应的板边长。

## `design.json`

文件与该次任务的模型和报告位于同一目录。`partName` 是有效的 Windows 文件名主体。`units` 固定为 `mm`，`depthMm` 是拉伸高度或板厚，`assumptions` 记录用户允许采用的假设。输入应使用 JSON 数字表示尺寸。

四孔安装板输入示例

```json
{
  "schemaVersion": 1,
  "partName": "FourHolePlate",
  "units": "mm",
  "profile": { "type": "rectangle", "lengthMm": 100, "widthMm": 60 },
  "depthMm": 8,
  "holes": { "diameterMm": 6, "pitchXMm": 80, "pitchYMm": 40 },
  "assumptions": []
}
```

板坯省略 `holes`。圆柱使用 `"profile": { "type": "circle", "diameterMm": 40 }`、`"depthMm": 60`，并省略 `holes`。

## 执行与核验

从使用该技能的项目根目录创建一个新任务目录，并取得 `design.json` 的保存路径。

```powershell
$taskName = 'FourHolePlate-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$taskDirectory = New-Item -ItemType Directory -Path (Join-Path '.\outputs' $taskName)
$designPath = Join-Path $taskDirectory.FullName 'design.json'
```

将上面的示例 JSON 以 UTF-8 保存到 `$designPath`。用 64 位 Windows PowerShell 5.1 运行技能中的脚本，下面以项目安装路径为例。技能安装在其他目录时，将 `$skillDirectory` 改为实际目录。

```powershell
$skillDirectory = '.\.agents\skills\solidworks-cad'
$scriptPath = Join-Path $skillDirectory 'scripts\Invoke-SolidWorksPart.ps1'
powershell.exe -NoProfile -STA -File $scriptPath -DesignPath $designPath
```

脚本通过 Windows 的 SOLIDWORKS COM 注册定位安装目录。若报告停在 `load-api` 阶段且提示找不到互操作库，可换用新任务目录并为脚本传入 `-ApiDirectory`，指向 SOLIDWORKS 安装目录下的 `api\redist`。该目录应包含 `SolidWorks.Interop.sldworks.dll` 和 `SolidWorks.Interop.swconst.dll`。

启动脚本负责读取 JSON 和加载本机 API 库。C# 在调用 API 时换算为米，创建特征并重建。主体特征名为 `BaseExtrusion`，孔位草图名为 `HoleLayout`，切除特征名为 `ThroughHoles`。修改孔径使用 `HoleDiameter@HoleLayout`，修改孔距使用 `PitchX@HoleLayout` 和 `PitchY@HoleLayout`。

脚本读取实体的极值点、圆柱面和两端孔口，核对外形尺寸、孔径、孔位和贯通状态。报告以 `0.01 mm` 作为几何数值核验阈值，并记录驱动尺寸、草图约束和 SOLIDWORKS 版本。`validation.json` 中的 `status` 为 `passed` 时即可交付。重试时创建新的任务目录。

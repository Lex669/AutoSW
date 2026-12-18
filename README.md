# AutoSW

AutoSW 是一个在 Windows 本机运行的 SOLIDWORKS Agent Skill。它根据自然语言描述的尺寸生成可编辑的 SOLIDWORKS 原生零件（`.SLDPRT`），并通过 SOLIDWORKS API 核验实际几何。

## 支持的建模任务

- 圆柱，按直径和高度建模。
- 矩形板，按长度、宽度和厚度建模。
- 居中四通孔安装板，在矩形板上按孔径和横纵孔距布置四个对称通孔。

生成的零件保留草图、拉伸和切除特征，可在 SOLIDWORKS 特征树中调整驱动尺寸。保存前会核对外形、厚度和适用的孔径、孔位与贯通状态，几何核验容差为 `0.01 mm`。

## 安装

### 环境要求

- 64 位 Windows 和 Windows PowerShell 5.1。
- 本机安装 SOLIDWORKS 桌面版及其 API 互操作库，并在 SOLIDWORKS 的「工具 → 选项 → 系统选项 → 默认模板」中配置零件模板。[SOLIDWORKS 默认模板说明](https://help.solidworks.com/2023/english/SolidWorks/sldworks/HIDD_OPTIONS_TEMPLATE_DEFAULTS_options.htm)
- Git、Node.js 22.20.0 或更高版本，以及 npm 提供的 `npx`。[skills CLI 环境要求](https://github.com/vercel-labs/skills#quick-start)

### 通过 `npx skills` 安装

1. 在目标项目目录打开终端，运行以下命令，并按提示选择要使用该技能的助手。

   ```powershell
   npx skills add Lex669/AutoSW --skill solidworks-cad
   ```

2. 项目安装后运行 `npx skills list`，全局安装后运行 `npx skills list -g`，确认列表中有 `solidworks-cad`。[skills CLI 命令参考](https://github.com/vercel-labs/skills/blob/main/docs/commands.md#skills-list)

## 使用示例

在支持 Agent Skills 的助手中打开目标项目，输入类似下面的建模需求。

> 用 SOLIDWORKS 建一块长 100 mm、宽 60 mm、厚 8 mm 的安装板。四个直径 6 mm 的通孔相对板中心对称，横向孔距 80 mm，纵向孔距 40 mm。请交付原生零件和核验报告。

每次任务默认写入项目的 `outputs/` 下的新目录，也可以指定其他目录。核验通过后，同一目录包含以下文件。

- `<零件名>.SLDPRT` 保存可编辑的原生零件。
- `design.json` 记录输入尺寸、孔位和设计假设，单位为毫米。
- `validation.json` 记录核验状态、实测尺寸、草图约束和驱动尺寸名称。

JSON 格式、手动运行命令及 API 目录配置见[工作流与设计输入](skills/solidworks-cad/references/workflow.md)。

## 更新日志

### 2026-12-18 · 首版

- 提供圆柱、矩形板和居中四通孔安装板的建模与几何核验。
- 输出可编辑的 SOLIDWORKS 零件、设计输入和核验报告。
- 发布 `solidworks-cad` 技能，支持通过 `npx skills` 从 GitHub 安装。

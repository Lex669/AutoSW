---
name: solidworks-cad
description: 在 Windows 本机使用 SolidWorks API，从中文尺寸需求创建并核验可编辑的原生零件。用于圆柱、矩形板和居中四通孔安装板等单零件三维制图。
license: Apache-2.0
compatibility: 需要 64 位 Windows、Windows PowerShell 5.1 和本机安装的 SOLIDWORKS 桌面版及其 API 互操作库。
---

# SolidWorks 单零件制图

先阅读 [工作流与设计输入](references/workflow.md)。用用户给定的基准和尺寸组织特征顺序。遇到影响几何的缺项时，只询问必要的尺寸、单位或定位方式。允许采用的假设写入设计记录。

为每次制图在项目 `outputs` 下创建一个新的任务目录，也可以使用用户指定的目录。在任务目录中写入 `design.json`，再用 64 位 Windows PowerShell 5.1 执行本 Skill 的 `scripts/Invoke-SolidWorksPart.ps1 -DesignPath <design.json>`。

首版使用默认零件模板的第一个基准面，在其原点建立居中轮廓并单向定深拉伸。支持圆形和矩形轮廓，以及矩形板的居中四通孔。若请求超出这些特征，说明可建的部分和后续建模步骤，并记录需要扩展的特征。

以 `validation.json` 的实测结果判定交付。核验通过时，交付 `.SLDPRT`、`design.json` 和 `validation.json`，并告诉用户驱动尺寸在特征树中的位置。失败时说明发生的步骤和实测差异。任务重试使用新的目录，便于追溯每次结果。

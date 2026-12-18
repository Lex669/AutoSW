using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksCad
{
    public sealed class PartDesign
    {
        public string Profile { get; set; }
        public double DepthMm { get; set; }
        public double DiameterMm { get; set; }
        public double LengthMm { get; set; }
        public double WidthMm { get; set; }
        public HolePattern Holes { get; set; }
    }

    public sealed class HolePattern
    {
        public double DiameterMm { get; set; }
        public double PitchXMm { get; set; }
        public double PitchYMm { get; set; }
    }

    public static class PartBuilder
    {
        public static Dictionary<string, object> Build(PartDesign design, string outputPath)
        {
            string stage = "connect";
            ISldWorks app = null;
            IModelDoc2 part = null;
            string stagedPartPath = null;
            try
            {
                app = Connect();
                app.Visible = true;

                stage = "new-part";
                string template = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
                if (!File.Exists(template))
                    throw new InvalidOperationException("请在 SolidWorks 系统选项中指定有效的默认零件模板。" + template);

                part = (IModelDoc2)app.NewDocument(template, 0, 0, 0);
                if (part == null || part.GetType() != (int)swDocumentTypes_e.swDocPART)
                    throw new InvalidOperationException("无法从默认模板创建零件文档。");

                part.ShowFeatureErrorDialog = false;
                IFeature plane = FindReferencePlane(part);
                int promptOption = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
                bool inputPrompt = app.GetUserPreferenceToggle(promptOption);
                if (inputPrompt)
                    app.SetUserPreferenceToggle(promptOption, false);
                try
                {
                    stage = "base-sketch";
                    ISketch baseSketch = BeginSketch(part, plane, "BaseProfile");
                    var baseCoordinates = new SketchCoordinates(app, baseSketch);
                    if (design.Profile == "circle")
                        DrawBaseCircle(part, baseCoordinates, design.DiameterMm);
                    else
                        DrawCenteredRectangle(part, baseSketch, baseCoordinates, design.LengthMm, design.WidthMm,
                            "Length", "Width", false);

                    stage = "base-extrusion";
                    Extrude(part, design.DepthMm);

                    if (design.Holes != null)
                    {
                        stage = "hole-sketch";
                        ISketch holeSketch = BeginSketch(part, plane, "HoleLayout");
                        DrawHolePattern(part, holeSketch, new SketchCoordinates(app, holeSketch), design.Holes);

                        stage = "through-cut";
                        CutThrough(part);
                    }
                }
                finally
                {
                    if (inputPrompt)
                        app.SetUserPreferenceToggle(promptOption, true);
                }

                stage = "validation";
                Dictionary<string, object> result = PartValidation.Inspect(app, part, design);

                stage = "save";
                part.ClearSelection2(true);
                part.ShowNamedView2("*Isometric", (int)swStandardViews_e.swIsometricView);
                part.ViewZoomtofit2();

                // 通过暂存文件提交已核验的零件。File.Move 在目标重名时会失败。
                stagedPartPath = Path.Combine(Path.GetDirectoryName(outputPath), "AutoSW-" + Guid.NewGuid().ToString("N") + ".SLDPRT");
                int errors = 0;
                int warnings = 0;
                bool saved = part.Extension.SaveAs3(stagedPartPath,
                    (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                    null, null, ref errors, ref warnings);
                if (!saved || errors != 0 || !File.Exists(stagedPartPath))
                    throw new IOException("保存 SolidWorks 零件失败，错误代码 " + errors + "，警告代码 " + warnings + "。");

                app.CloseDoc(part.GetTitle());
                part = null;
                File.Move(stagedPartPath, outputPath);
                result.Add("saveWarnings", warnings);
                return result;
            }
            catch (Exception error)
            {
                string message = error.Message;
                if (part != null)
                {
                    try { app.CloseDoc(part.GetTitle()); }
                    catch (Exception closeError) { message += " 关闭本次零件失败。" + closeError.Message; }
                }
                if (stagedPartPath != null)
                {
                    try { File.Delete(stagedPartPath); }
                    catch (Exception deleteError) { message += " 清理本次暂存文件失败。" + deleteError.Message; }
                }

                var failure = new InvalidOperationException(message, error);
                failure.Data["stage"] = stage;
                throw failure;
            }
        }

        internal static ISldWorks Connect()
        {
            const string programId = "SldWorks.Application";
            const int noRunningInstance = unchecked((int)0x800401E3);
            try
            {
                return (ISldWorks)Marshal.GetActiveObject(programId);
            }
            catch (COMException error)
            {
                if (error.ErrorCode != noRunningInstance)
                    throw;
                return (ISldWorks)Activator.CreateInstance(Type.GetTypeFromProgID(programId, true));
            }
        }

        private static IFeature FindReferencePlane(IModelDoc2 part)
        {
            // API 特征类型适用于各种界面语言。
            for (IFeature feature = part.IFirstFeature(); feature != null; feature = feature.IGetNextFeature())
                if (feature.GetTypeName2() == "RefPlane")
                    return feature;
            throw new InvalidOperationException("零件模板中找不到基准面。");
        }

        private static ISketch BeginSketch(IModelDoc2 part, IFeature plane, string name)
        {
            part.ClearSelection2(true);
            if (!plane.Select2(false, 0))
                throw new InvalidOperationException("无法选择草图基准面。");

            part.SketchManager.InsertSketch(true);
            ISketch sketch = part.SketchManager.ActiveSketch;
            if (sketch == null)
                throw new InvalidOperationException("无法进入草图编辑模式。" + name);
            ((IFeature)sketch).Name = name;
            return sketch;
        }

        private static void DrawBaseCircle(IModelDoc2 part, SketchCoordinates coordinates, double diameterMm)
        {
            double radius = SketchCoordinates.ToMeters(diameterMm) / 2;
            ISketchManager manager = part.SketchManager;
            ISketchSegment circle;

            // 用明确的原点和约束绘制圆，避免自动捕捉改变精确位置。
            manager.AddToDB = true;
            try { circle = manager.CreateCircleByRadius(0, 0, 0, radius); }
            finally { manager.AddToDB = false; }
            if (circle == null)
                throw new InvalidOperationException("无法创建原点圆。");

            FixPoint(part, ((ISketchArc)circle).IGetCenterPoint2());
            AddDimension(part, circle, coordinates, "Diameter", diameterMm, 1.5 * radius, radius, true);
        }

        private static void DrawCenteredRectangle(IModelDoc2 part, ISketch sketch, SketchCoordinates coordinates,
            double lengthMm, double widthMm, string lengthName, string widthName, bool construction)
        {
            double halfLength = SketchCoordinates.ToMeters(lengthMm) / 2;
            double halfWidth = SketchCoordinates.ToMeters(widthMm) / 2;
            ISketchManager manager = part.SketchManager;
            ISketchSegment[] perimeter;
            ISketchPoint[] corners;
            ISketchSegment diagonal;
            ISketchPoint origin;

            // 用构造对角线和固定中点把矩形居中。长宽变化时，四角绕原点对称移动。
            manager.AddToDB = true;
            try
            {
                var created = manager.CreateCornerRectangle(-halfLength, -halfWidth, 0, halfLength, halfWidth, 0) as object[];
                if (created == null)
                    throw new InvalidOperationException("无法创建矩形轮廓。");
                perimeter = created.Cast<ISketchSegment>().Where(segment => !segment.ConstructionGeometry).ToArray();
                corners = GetCorners(sketch, halfLength, halfWidth);
                diagonal = manager.CreateCenterLine(-halfLength, -halfWidth, 0, halfLength, halfWidth, 0);
                origin = manager.CreatePoint(0, 0, 0);
            }
            finally { manager.AddToDB = false; }

            if (perimeter.Length != 4 || diagonal == null || origin == null)
                throw new InvalidOperationException("矩形或其中心基准创建不完整。");

            var diagonalLine = (ISketchLine)diagonal;
            MergePoints(part, corners.Single(point => point.X < 0 && point.Y < 0), diagonalLine.IGetStartPoint2());
            MergePoints(part, corners.Single(point => point.X > 0 && point.Y > 0), diagonalLine.IGetEndPoint2());
            FixPoint(part, origin);
            if (!origin.Select4(false, null) || !diagonal.Select4(true, null))
                throw new InvalidOperationException("无法选择矩形中心约束所需的点和对角线。");
            part.SketchAddConstraints("sgATMIDDLE");
            part.ClearSelection2(true);

            ISketchSegment bottom = perimeter.Single(segment => IsLowerSide((ISketchLine)segment));
            ISketchSegment left = perimeter.Single(segment => IsLeftSide((ISketchLine)segment));
            if (construction)
                foreach (ISketchSegment segment in perimeter)
                    segment.ConstructionGeometry = true;

            AddDimension(part, bottom, coordinates, lengthName, lengthMm, 0, -1.35 * halfWidth, false);
            AddDimension(part, left, coordinates, widthName, widthMm, -1.35 * halfLength, 0, false);
        }

        private static bool IsLowerSide(ISketchLine line)
        {
            ISketchPoint start = line.IGetStartPoint2();
            ISketchPoint end = line.IGetEndPoint2();
            return start.Y < 0 && end.Y < 0;
        }

        private static bool IsLeftSide(ISketchLine line)
        {
            ISketchPoint start = line.IGetStartPoint2();
            ISketchPoint end = line.IGetEndPoint2();
            return start.X < 0 && end.X < 0;
        }

        private static ISketchPoint[] GetCorners(ISketch sketch, double halfLength, double halfWidth)
        {
            var points = (object[])sketch.GetSketchPoints2();
            var corners = points.Cast<ISketchPoint>()
                .Where(point => Math.Abs(point.X) > halfLength / 2 && Math.Abs(point.Y) > halfWidth / 2)
                .ToArray();
            if (corners.Length != 4)
                throw new InvalidOperationException("未能识别矩形的四个角点。");
            return corners;
        }

        private static void DrawHolePattern(IModelDoc2 part, ISketch sketch, SketchCoordinates coordinates, HolePattern holes)
        {
            DrawCenteredRectangle(part, sketch, coordinates, holes.PitchXMm, holes.PitchYMm, "PitchX", "PitchY", true);
            var corners = GetCorners(sketch, SketchCoordinates.ToMeters(holes.PitchXMm) / 2,
                SketchCoordinates.ToMeters(holes.PitchYMm) / 2).OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
            double radius = SketchCoordinates.ToMeters(holes.DiameterMm) / 2;
            double dimensionX = corners[0].X - 1.5 * radius;
            double dimensionY = corners[0].Y - 1.5 * radius;
            var holeCircles = new ISketchSegment[corners.Length];
            ISketchManager manager = part.SketchManager;
            manager.AddToDB = true;
            try
            {
                for (int i = 0; i < corners.Length; i++)
                {
                    holeCircles[i] = manager.CreateCircleByRadius(corners[i].X, corners[i].Y, 0, radius);
                    if (holeCircles[i] == null)
                        throw new InvalidOperationException("无法创建第 " + (i + 1) + " 个孔的圆轮廓。");
                }
            }
            finally { manager.AddToDB = false; }

            // 圆心与矩形角点合并。后三个圆使用与首圆相同的直径。
            for (int i = 0; i < corners.Length; i++)
                MergePoints(part, corners[i], ((ISketchArc)holeCircles[i]).IGetCenterPoint2());
            for (int i = 1; i < holeCircles.Length; i++)
            {
                if (!holeCircles[0].Select4(false, null) || !holeCircles[i].Select4(true, null))
                    throw new InvalidOperationException("无法选择用于等径约束的两个圆。");
                part.SketchAddConstraints("sgSAMELENGTH");
                part.ClearSelection2(true);
            }

            AddDimension(part, holeCircles[0], coordinates, "HoleDiameter", holes.DiameterMm, dimensionX, dimensionY, true);
        }

        private static void MergePoints(IModelDoc2 part, ISketchPoint first, ISketchPoint second)
        {
            part.ClearSelection2(true);
            if (first == null || second == null || !first.Select4(false, null) || !second.Select4(true, null))
                throw new InvalidOperationException("无法选择要合并的两个草图点。");
            part.SketchAddConstraints("sgMERGEPOINTS");
            part.ClearSelection2(true);
        }

        private static void FixPoint(IModelDoc2 part, ISketchPoint point)
        {
            part.ClearSelection2(true);
            if (point == null || !point.Select4(false, null))
                throw new InvalidOperationException("无法选择要固定的草图原点。");
            part.SketchAddConstraints("sgFIXED");
            part.ClearSelection2(true);
        }

        private static void AddDimension(IModelDoc2 part, ISketchSegment segment, SketchCoordinates coordinates,
            string name, double expectedMm, double sketchX, double sketchY, bool diameter)
        {
            part.ClearSelection2(true);
            if (!segment.Select4(false, null))
                throw new InvalidOperationException("无法选择尺寸的草图实体。" + name);

            double[] textPosition = coordinates.ToModel(sketchX, sketchY, 0);
            object display = diameter
                ? part.AddDiameterDimension2(textPosition[0], textPosition[1], textPosition[2])
                : part.AddDimension2(textPosition[0], textPosition[1], textPosition[2]);
            NameDrivingDimension(display as IDisplayDimension, name, expectedMm);
            part.ClearSelection2(true);
        }

        private static void NameDrivingDimension(IDisplayDimension display, string name, double expectedMm)
        {
            IDimension dimension = display == null ? null : display.GetDimension2(0);
            if (dimension == null || dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving)
                throw new InvalidOperationException("无法创建原生驱动尺寸。" + name);
            PartValidation.RequireNear(name, expectedMm, SketchCoordinates.ToMillimeters(dimension.SystemValue));
            dimension.Name = name;
        }

        private static void Extrude(IModelDoc2 part, double depthMm)
        {
            int blind = (int)swEndConditions_e.swEndCondBlind;
            IFeature feature = part.FeatureManager.FeatureExtrusion3(
                Sd: true, Flip: false, Dir: false, T1: blind, T2: blind,
                D1: SketchCoordinates.ToMeters(depthMm), D2: 0,
                Dchk1: false, Dchk2: false, Ddir1: false, Ddir2: false, Dang1: 0, Dang2: 0,
                OffsetReverse1: false, OffsetReverse2: false, TranslateSurface1: false, TranslateSurface2: false,
                Merge: true, UseFeatScope: false, UseAutoSelect: true,
                T0: (int)swStartConditions_e.swStartSketchPlane, StartOffset: 0, FlipStartOffset: false);
            if (feature == null)
                throw new InvalidOperationException("无法创建主体拉伸凸台。");
            feature.Name = "BaseExtrusion";
            NameDrivingDimension(feature.GetFirstDisplayDimension() as IDisplayDimension, "Depth", depthMm);
        }

        private static void CutThrough(IModelDoc2 part)
        {
            part.ClearSelection2(true);
            int throughAll = (int)swEndConditions_e.swEndCondThroughAll;
            // 在同一基准面起切，反转默认切除方向，使其沿主体拉伸方向贯穿板厚。
            IFeature feature = part.FeatureManager.FeatureCut4(
                Sd: true, Flip: false, Dir: true, T1: throughAll, T2: (int)swEndConditions_e.swEndCondBlind,
                D1: 0, D2: 0, Dchk1: false, Dchk2: false, Ddir1: false, Ddir2: false, Dang1: 0, Dang2: 0,
                OffsetReverse1: false, OffsetReverse2: false, TranslateSurface1: false, TranslateSurface2: false,
                NormalCut: false, UseFeatScope: false, UseAutoSelect: true,
                AssemblyFeatureScope: false, AutoSelectComponents: false, PropagateFeatureToParts: false,
                T0: (int)swStartConditions_e.swStartSketchPlane, StartOffset: 0, FlipStartOffset: false, OptimizeGeometry: false);
            if (feature == null)
                throw new InvalidOperationException("无法创建四孔贯穿切除。");
            feature.Name = "ThroughHoles";
        }
    }
}

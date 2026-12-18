using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksCad
{
    // 文档以模型坐标存储实体，核验时回到草图坐标读取轮廓和孔位。
    internal sealed class SketchCoordinates
    {
        private const double MillimetersPerMeter = 1000;
        private readonly IMathUtility math;
        private readonly MathTransform modelToSketch;
        private readonly MathTransform sketchToModel;

        internal SketchCoordinates(ISldWorks app, ISketch sketch)
        {
            math = app.IGetMathUtility();
            modelToSketch = sketch.ModelToSketchTransform;
            sketchToModel = modelToSketch.IInverse();
        }

        internal double[] ToModel(double x, double y, double z)
        {
            return Transform(x, y, z, sketchToModel);
        }

        internal double[] ToSketch(double x, double y, double z)
        {
            return Transform(x, y, z, modelToSketch);
        }

        internal double[] ModelDirection(int sketchAxis)
        {
            var axis = new double[3];
            axis[sketchAxis] = 1;
            var from = ToModel(0, 0, 0);
            var to = ToModel(axis[0], axis[1], axis[2]);
            return new[] { to[0] - from[0], to[1] - from[1], to[2] - from[2] };
        }

        private double[] Transform(double x, double y, double z, MathTransform transform)
        {
            var point = (IMathPoint)math.CreatePoint(new[] { x, y, z });
            return (double[])point.IMultiplyTransform(transform).ArrayData;
        }

        internal static double ToMeters(double mm) { return mm / MillimetersPerMeter; }
        internal static double ToMillimeters(double meters) { return meters * MillimetersPerMeter; }
    }

    internal static class PartValidation
    {
        internal const double ToleranceMm = 0.01;

        // 正式保存前以及重新打开验收件时，均可通过实体与驱动尺寸核验设计。
        internal static Dictionary<string, object> Inspect(ISldWorks app, IModelDoc2 part, PartDesign design)
        {
            if (part.SketchManager.ActiveSketch != null || !part.ForceRebuild3(false))
                throw new InvalidOperationException("完整重建失败，或零件仍处于草图编辑中。");

            var partDocument = (IPartDoc)part;
            var featureWarnings = new Dictionary<string, int>();
            var sketches = new Dictionary<string, string>();
            var dimensions = new Dictionary<string, double>();

            IFeature baseProfile = CheckFeature(partDocument, "BaseProfile", featureWarnings);
            ISketch baseSketch = CheckSketch(baseProfile, sketches);
            CheckFeature(partDocument, "BaseExtrusion", featureWarnings);
            CheckDimension(part, dimensions, "Depth@BaseExtrusion", design.DepthMm);
            bool round = design.Profile == "circle";
            if (round)
                CheckDimension(part, dimensions, "Diameter@BaseProfile", design.DiameterMm);
            else
            {
                CheckDimension(part, dimensions, "Length@BaseProfile", design.LengthMm);
                CheckDimension(part, dimensions, "Width@BaseProfile", design.WidthMm);
            }
            if (design.Holes != null)
            {
                CheckSketch(CheckFeature(partDocument, "HoleLayout", featureWarnings), sketches);
                CheckFeature(partDocument, "ThroughHoles", featureWarnings);
                CheckDimension(part, dimensions, "HoleDiameter@HoleLayout", design.Holes.DiameterMm);
                CheckDimension(part, dimensions, "PitchX@HoleLayout", design.Holes.PitchXMm);
                CheckDimension(part, dimensions, "PitchY@HoleLayout", design.Holes.PitchYMm);
            }

            var bodies = partDocument.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            if (bodies == null || bodies.Length != 1)
                throw new InvalidOperationException("预期恰好一个实体，实测实体数量 " + (bodies == null ? 0 : bodies.Length) + "。");

            var coordinates = new SketchCoordinates(app, baseSketch);
            var body = (IBody2)bodies[0];
            double halfX = (round ? design.DiameterMm : design.LengthMm) / 2;
            double halfY = (round ? design.DiameterMm : design.WidthMm) / 2;
            var lower = new[] { -halfX, -halfY, 0 };
            var upper = new[] { halfX, halfY, design.DepthMm };
            var measured = new double[3];
            for (int i = 0; i < measured.Length; i++)
            {
                double minimum = Extreme(body, coordinates, i, -1);
                double maximum = Extreme(body, coordinates, i, 1);
                RequireNear("实体下界 " + "XYZ"[i], lower[i], minimum);
                RequireNear("实体上界 " + "XYZ"[i], upper[i], maximum);
                measured[i] = maximum - minimum;
            }

            List<CylinderWall> walls = MeasureCylinders(body, coordinates, design.DepthMm);
            var holes = new List<Dictionary<string, object>>();
            double expectedArea = design.LengthMm * design.WidthMm;
            if (round)
            {
                if (walls.Count != 1 || !walls[0].HasBothRims)
                    throw new InvalidOperationException("圆柱应有完整的圆柱侧壁与上下端口。");
                RequireNear("圆柱直径", design.DiameterMm, walls[0].DiameterMm);
                RequireNear("圆柱中心 X", 0, walls[0].XMm);
                RequireNear("圆柱中心 Y", 0, walls[0].YMm);
                expectedArea = Math.PI * halfX * halfX;
            }
            else if (design.Holes != null)
            {
                holes = CheckHoles(walls, design.Holes);
                expectedArea -= Math.PI * design.Holes.DiameterMm * design.Holes.DiameterMm;
            }
            else if (walls.Count != 0)
            {
                throw new InvalidOperationException("矩形板坯出现了未经设计的圆柱面。");
            }

            var properties = (IMassProperty2)part.Extension.CreateMassProperty2();
            properties.UseSystemUnits = true;
            double volumeMm3 = properties.Volume * 1e9;
            double expectedVolume = expectedArea * design.DepthMm;
            if (double.IsNaN(volumeMm3) || Math.Abs(volumeMm3 - expectedVolume) > Math.Max(0.0001, expectedVolume * 1e-6))
                throw new InvalidOperationException("实体体积与轮廓和孔位不符。期望 " + expectedVolume + " mm³，实测 " + volumeMm3 + " mm³。");

            var report = new Dictionary<string, object>
            {
                { "solidWorksVersion", app.RevisionNumber() },
                { "solidBodies", bodies.Length },
                { "toleranceMm", ToleranceMm },
                { "profile", design.Profile },
                { "depthMm", measured[2] },
                { "volumeMm3", volumeMm3 },
                { "sketchConstraintStatus", sketches },
                { "drivingDimensionsMm", dimensions },
                { "featureWarnings", featureWarnings },
                { "throughHoles", holes }
            };
            if (round)
                report.Add("diameterMm", walls[0].DiameterMm);
            else
            {
                report.Add("lengthMm", measured[0]);
                report.Add("widthMm", measured[1]);
            }
            return report;
        }

        private static IFeature CheckFeature(IPartDoc part, string name, Dictionary<string, int> warnings)
        {
            var feature = part.FeatureByName(name) as IFeature;
            if (feature == null)
                throw new InvalidOperationException("找不到预期的特征。" + name);
            bool warning;
            int code = feature.GetErrorCode2(out warning);
            if (code != 0)
            {
                if (!warning)
                    throw new InvalidOperationException(name + " 的特征错误代码为 " + code + "。");
                warnings.Add(name, code);
            }
            return feature;
        }

        private static ISketch CheckSketch(IFeature feature, Dictionary<string, string> statuses)
        {
            var sketch = feature.GetSpecificFeature2() as ISketch;
            if (sketch == null)
                throw new InvalidOperationException("找不到预期的草图。" + feature.Name);
            var status = (swConstrainedStatus_e)sketch.GetConstrainedStatus();
            if (status != swConstrainedStatus_e.swFullyConstrained)
                throw new InvalidOperationException(feature.Name + " 的草图约束状态为 " + status + "。");
            statuses.Add(feature.Name, status.ToString());
            return sketch;
        }

        private static void CheckDimension(IModelDoc2 part, Dictionary<string, double> dimensions, string name, double expectedMm)
        {
            var dimension = part.Parameter(name) as IDimension;
            if (dimension == null || dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving)
                throw new InvalidOperationException("缺少可编辑的驱动尺寸。" + name);
            double actualMm = SketchCoordinates.ToMillimeters(dimension.SystemValue);
            RequireNear(name, expectedMm, actualMm);
            dimensions.Add(name, actualMm);
        }

        private static double Extreme(IBody2 body, SketchCoordinates coordinates, int axis, int sign)
        {
            double[] direction = coordinates.ModelDirection(axis);
            double x, y, z;
            if (!body.GetExtremePoint(sign * direction[0], sign * direction[1], sign * direction[2], out x, out y, out z))
                throw new InvalidOperationException("读取实体极值点失败。方向 " + "XYZ"[axis] + "。");
            return SketchCoordinates.ToMillimeters(coordinates.ToSketch(x, y, z)[axis]);
        }

        private static List<CylinderWall> MeasureCylinders(IBody2 body, SketchCoordinates coordinates, double depthMm)
        {
            var walls = new List<CylinderWall>();
            foreach (IFace2 face in (object[])body.GetFaces())
            {
                ISurface surface = face.IGetSurface();
                if (!surface.IsCylinder())
                    continue;

                var parameters = (double[])surface.CylinderParams;
                var center = coordinates.ToSketch(parameters[0], parameters[1], parameters[2]);
                var onAxis = coordinates.ToSketch(parameters[0] + parameters[3], parameters[1] + parameters[4], parameters[2] + parameters[5]);
                if (Math.Abs(center[0] - onAxis[0]) > 1e-8 || Math.Abs(center[1] - onAxis[1]) > 1e-8)
                    throw new InvalidOperationException("圆柱面的轴线偏离了板厚或拉伸方向。");

                // 沿圆柱面检查两条圆边，确认它与零件的两个端面相交。
                double lowerRim = double.PositiveInfinity;
                double upperRim = double.NegativeInfinity;
                foreach (IEdge edge in (object[])face.GetEdges())
                {
                    ICurve curve = edge.IGetCurve();
                    if (curve == null || !curve.IsCircle())
                        continue;
                    var circle = (double[])curve.CircleParams;
                    double z = SketchCoordinates.ToMillimeters(coordinates.ToSketch(circle[0], circle[1], circle[2])[2]);
                    lowerRim = Math.Min(lowerRim, z);
                    upperRim = Math.Max(upperRim, z);
                }

                walls.Add(new CylinderWall
                {
                    XMm = SketchCoordinates.ToMillimeters(center[0]),
                    YMm = SketchCoordinates.ToMillimeters(center[1]),
                    DiameterMm = SketchCoordinates.ToMillimeters(2 * parameters[6]),
                    HasBothRims = lowerRim < upperRim && Math.Abs(lowerRim) <= ToleranceMm && Math.Abs(upperRim - depthMm) <= ToleranceMm
                });
            }
            return walls;
        }

        private static List<Dictionary<string, object>> CheckHoles(List<CylinderWall> walls, HolePattern expected)
        {
            if (walls.Count != 4)
                throw new InvalidOperationException("预期四个通孔，实测圆柱孔壁数量 " + walls.Count + "。");
            var results = new List<Dictionary<string, object>>();
            foreach (int xSign in new[] { -1, 1 })
            foreach (int ySign in new[] { -1, 1 })
            {
                double x = xSign * expected.PitchXMm / 2;
                double y = ySign * expected.PitchYMm / 2;
                var candidates = walls.Where(wall => Math.Abs(x - wall.XMm) <= ToleranceMm && Math.Abs(y - wall.YMm) <= ToleranceMm).ToArray();
                if (candidates.Length != 1)
                    throw new InvalidOperationException("指定位置未找到唯一孔壁。坐标 (" + x + ", " + y + ") mm。");
                CylinderWall match = candidates[0];
                RequireNear("孔径", expected.DiameterMm, match.DiameterMm);
                if (!match.HasBothRims)
                    throw new InvalidOperationException("孔壁未同时到达板的两个端面。坐标 (" + x + ", " + y + ") mm。");
                results.Add(new Dictionary<string, object>
                {
                    { "xMm", match.XMm }, { "yMm", match.YMm }, { "diameterMm", match.DiameterMm }, { "throughAll", true }
                });
                walls.Remove(match);
            }
            return results;
        }

        internal static void RequireNear(string label, double expected, double actual)
        {
            if (double.IsNaN(actual) || Math.Abs(expected - actual) > ToleranceMm)
                throw new InvalidOperationException(label + "超出核验阈值。期望 " + expected + " mm，实测 " + actual + " mm。");
        }

        private sealed class CylinderWall
        {
            internal double XMm;
            internal double YMm;
            internal double DiameterMm;
            internal bool HasBothRims;
        }
    }
}

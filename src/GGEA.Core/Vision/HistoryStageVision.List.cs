using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GGEA.App.Vision;

public sealed partial class HistoryStageVision
{
    /// <summary>只看左列卡面主体，排除右侧动态海报、NEW 角标和选中框。行间亮度差用于判断拖动后是否换页，
    /// 不作为任何作品身份或点击坐标的依据。</summary>
    private static ulong ListSignature(Mat patch)
    {
        using var cards = new Mat(patch, new Rect(80, 0, 100, patch.Height));
        using var small = new Mat();
        Cv2.Resize(cards, small, new Size(8, 9), interpolation: InterpolationFlags.Area);
        ulong signature = 0;
        for (var y = 0; y < 8; y++)
        for (var x = 0; x < 8; x++)
            if (small.At<byte>(y, x) > small.At<byte>(y + 1, x))
                signature |= 1UL << (y * 8 + x);
        return signature;
    }

    /// <summary>只授权点击左侧卡片。缩略图与原图共用同一套内点、旋转和尺度约束，不承担选中确认。</summary>
    private Roi? LocateListCandidate(Mat patch, KeyPoint[] points, Mat descriptors, int targetId, CancellationToken ct)
    {
        foreach (var lazy in _logos[targetId])
        {
            var logo = lazy.Value;
            if (Find(logo) is not { } pose) continue;
            var bounds = Bounds(pose, logo, ListRegion);
            if (bounds.X < 0 || bounds.Y < ListRegion.Y || bounds.X + bounds.Width > 385 ||
                bounds.Y + bounds.Height > ListRegion.Y + ListRegion.Height) continue;

            // 例如普通 Astray 也能给 X Astray 提供足量特征点。仅比较落在同一卡片的同组标志，
            // 避免另一行的真实作品挤掉当前候选。没有足够区分度时不点，继续看下一屏。
            if (DistinctFromRivals(logo, pose, bounds)) return bounds;
        }
        return null;

        Transform? Find(Logo logo)
        {
            ct.ThrowIfCancellationRequested();
            if (Locate(logo, points, descriptors, 3, .16, .36, ct) is { } original) return original;
            var small = logo.ForList(_sift);
            return small.Descriptors.Rows < 12 ? null : Locate(small, points, descriptors, 3, .16, .36, ct);
        }

        bool DistinctFromRivals(Logo logo, Transform pose, Roi bounds)
        {
            foreach (var id in _catalog.ConfusableWith(targetId))
            {
                if (id == targetId) continue;
                foreach (var other in _logos[id])
                {
                    var rival = other.Value;
                    if (Find(rival) is not { } rivalPose) continue;
                    var rivalBounds = Bounds(rivalPose, rival, ListRegion);
                    if (Math.Abs(bounds.CenterY - rivalBounds.CenterY) > Math.Min(bounds.Height, rivalBounds.Height) / 2) continue;
                    var difference = Correlations(patch, logo, pose).Whole - Correlations(patch, rival, rivalPose).Whole;
                    if (difference >= .06) continue;
                    if (difference <= -.06 || !(ListSubtitle(patch, logo, pose, bounds) -
                        ListSubtitle(patch, rival, rivalPose, rivalBounds) >= .15)) return false;
                }
            }
            return true;
        }
    }

    /// <summary>缩略图副标题只有几像素高，不透明掩码可能完全消失。按实测尺度比较底部文字的明暗纹理，
    /// 仅允许在同一行内补偿两个像素的取整偏移。此分数不用于中央大图或关卡页身份确认。</summary>
    private static double ListSubtitle(Mat patch, Logo logo, Transform pose, Roi bounds)
    {
        using var small = new Mat();
        var width = (int)Math.Round(logo.Gray.Width * pose.Scale);
        var height = (int)Math.Round(logo.Gray.Height * pose.Scale);
        Cv2.Resize(logo.Gray, small, new Size(width, height), interpolation: InterpolationFlags.Area);
        var left = (int)(width * .18);
        var top = (int)(height * .72);
        var band = new Rect(left, top, width - 2 * left, (int)(height * .92) - top);
        var around = new Rect(bounds.CenterX - ListRegion.X - width / 2 + left - 2,
            bounds.CenterY - ListRegion.Y - height / 2 + top - 2, band.Width + 4, band.Height + 4);
        if (around.Left < 0 || around.Top < 0 || around.Right > patch.Width || around.Bottom > patch.Height)
            return double.NaN;
        using var reference = new Mat(small, band);
        using var observed = new Mat(patch, around);
        using var scores = new Mat();
        Cv2.MatchTemplate(observed, reference, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double peak);
        return peak;
    }

    private sealed partial class Logo
    {
        private Logo? _listLogo;

        /// <summary>列表中 600–700 像素的原标志在 720p 下仅约 100 像素宽。先模拟缩小，再还原到原坐标提取
        /// 特征，避免 0083、0080 等细笔画在归一化后丢失匹配。按需创建，随原标志释放。</summary>
        public Logo ForList(SIFT sift) => _listLogo ??= new Logo(this, sift);

        private Logo(Logo original, SIFT sift)
        {
            try
            {
                var size = new Size((int)Math.Round(original.Gray.Width * .18), (int)Math.Round(original.Gray.Height * .18));
                using var reduced = new Mat();
                Cv2.Resize(original.Gray, reduced, size, interpolation: InterpolationFlags.Area);
                Cv2.Resize(reduced, Gray, original.Gray.Size());
                Cv2.Resize(original.Alpha, reduced, size, interpolation: InterpolationFlags.Area);
                Cv2.Resize(reduced, Alpha, original.Alpha.Size());
                Cv2.Threshold(Alpha, Mask, 220, 255, ThresholdTypes.Binary);
                sift.DetectAndCompute(Gray, Mask, out var points, Descriptors);
                Points = points;
            }
            catch { Dispose(); throw; }
        }
    }
}

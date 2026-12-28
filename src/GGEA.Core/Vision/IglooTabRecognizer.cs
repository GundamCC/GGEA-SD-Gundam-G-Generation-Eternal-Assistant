using GGEA.App.Config;

namespace GGEA.App.Vision;

internal enum IglooTabState { Unknown, Locked, Available, Another }

/// <summary>MS IGLOO 的两个页签用蓝色底板表示选中。锁图标和文字亮态分别确认解锁状态。</summary>
internal sealed class IglooTabRecognizer
{
    private static TemplateImages Load(string suffix) =>
        new(ConfigService.ResolvePath($"resources/templates/stage/igloo_tab_{suffix}.png"),
            includeLowResolution: suffix == "lock");

    private readonly TemplateImages normal = Load("normal"), another = Load("another"), padlock = Load("lock");
    private readonly TemplateMatcher matcher = new();

    internal IglooTabState Read(ScreenImage screen, CancellationToken ct)
    {
        bool left = BluePanel(64), right = BluePanel(320);
        if (left == right) return IglooTabState.Unknown;
        if (left && !BrightText(normal.Primary, 88)) return IglooTabState.Unknown;
        if (padlock.Match(matcher, screen, .93, new(522, 118, 37, 42), ct) is not null)
            return left ? IglooTabState.Locked : IglooTabState.Unknown;
        if (!BrightText(another.Primary, 340)) return IglooTabState.Unknown;
        return right ? IglooTabState.Another : IglooTabState.Available;

        bool BluePanel(int x)
        {
            int blue = 0;
            for (int y = 140; y < 185; y += 4)
            for (int dx = 0; dx < 18; dx += 3)
            {
                int i = (y * screen.Width + x + dx) * 4;
                if (screen.Bgra[i] - screen.Bgra[i + 2] > 35 && screen.Bgra[i + 1] > screen.Bgra[i + 2]) blue++;
            }
            return blue >= 58;
        }

        bool BrightText(ScreenImage glyph, int x)
        {
            int ink = 0, lit = 0, extra = 0;
            for (int y = 0; y < glyph.Height; y++)
            for (int dx = 0; dx < glyph.Width; dx++)
            {
                int i = ((146 + y) * screen.Width + x + dx) * 4;
                bool bright = Math.Min(screen.Bgra[i], Math.Min(screen.Bgra[i + 1], screen.Bgra[i + 2])) >= 160;
                if (glyph.Bgra[(y * glyph.Width + dx) * 4] > 127)
                {
                    ink++;
                    if (bright) lit++;
                }
                else if (bright) extra++;
            }
            return lit >= ink * .75 && extra < ink;
        }
    }
}

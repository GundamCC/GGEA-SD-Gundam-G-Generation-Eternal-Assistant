using System.Security.Cryptography;

namespace GGEA.App.Automation;

/// <summary>只统计连续、逐字节相同的点击前画面和坐标。小计数变化也会中断序列，避免误停正常刷本。</summary>
internal sealed class TapLoopGuard
{
    private sealed record Step(int X, int Y, string Digest);
    private Step? _previous, _last;
    private int _same, _alternating;

    internal bool Repeated(int x, int y, byte[] png)
    {
        var current = new Step(x, y, Convert.ToHexString(SHA256.HashData(png)));
        _same = current == _last ? _same + 1 : 1;
        _alternating = current == _previous && current != _last ? _alternating + 1 : 2;
        _previous = _last;
        _last = current;
        return _same >= 12 || _alternating >= 12;
    }
}

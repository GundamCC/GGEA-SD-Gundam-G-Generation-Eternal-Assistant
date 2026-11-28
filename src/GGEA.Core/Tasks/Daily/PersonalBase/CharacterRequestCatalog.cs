using System.Globalization;
using System.IO;
using System.Text.Json;
using GGEA.App.Config;
using GGEA.App.Localization;
using GGEA.App.Vision;
using OpenCvSharp;

namespace GGEA.App.Tasks;

internal sealed record DeliveryOffer(string UnitId, string Unit, int MinimumLevel)
{
    internal string RoleId { get; init; } = "";
    internal int Number { get; init; }
}
internal sealed record StrengthOffer(string Id, string Series, int Amount);
internal sealed record StrengthRequest(string RoleId, string Name, StrengthOffer Offer, int Progress);

/// <summary>立绘、标题固定字样与数字编号共同定位委托；进度分母再与表中数量核对。</summary>
internal sealed class CharacterRequestCatalog(OnnxTextRecognizer ocr)
{
    private sealed record Role(string Id, string Name, byte[] Portrait, Dictionary<int, StrengthOffer> Requests);
    private static readonly Lazy<Role[]> Roles = new(() => JsonSerializer.Deserialize<Role[]>(File.ReadAllText(
        ConfigService.ResolvePath("resources/data/strengthen_requests.json"))) ?? throw new InvalidDataException());
    private static readonly Lazy<Dictionary<string, Dictionary<int, DeliveryOffer>>> Deliveries = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, DeliveryOffer>>>(File.ReadAllText(
            ConfigService.ResolvePath("resources/data/delivery_requests.json"))) ?? throw new InvalidDataException());
    // 每个执行服务独占一个 catalog，只把最后一次实际观察的原因交给当前栏位。
    internal string? FailureReason { get; private set; }

    private (Role Role, int Number)? ReadIdentity(ScreenImage frame, Roi title, CancellationToken ct, int numberHeight = 38)
    {
        FailureReason = null;
        var role = Identify(frame, ct);
        if (role is null)
        {
            FailureReason = L.Text("角色立绘未能唯一匹配");
            return null;
        }
        var suffix = UpgradeNumbers.Read(ocr, frame, new(title.X + title.Width + 1, title.Y - 2, 27, numberHeight), true, ct, out _);
        if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return (role, number);
        FailureReason = L.Format($"{role.Name}的委托编号未能读出");
        return null;
    }

    private T? MissingOffer<T>(string name, int number) where T : class
    {
        FailureReason = L.Format($"表中未找到{name}当前类型的有效委托 {number}");
        return null;
    }

    internal StrengthRequest? Read(ScreenImage frame, Roi title, CancellationToken ct)
    {
        if (ReadIdentity(frame, title, ct, 36) is not {} id) return null;
        if (!id.Role.Requests.TryGetValue(id.Number, out var offer) || offer.Amount is < 1 or > 5)
            return MissingOffer<StrengthRequest>(id.Role.Name, id.Number);
        var progress = ReadProgress(frame, offer.Amount, ct);
        return progress.HasValue ? new(id.Role.Id, id.Role.Name, offer, progress.Value) : null;
    }

    internal DevelopmentOrder? ReadDevelopment(ScreenImage frame, Roi title, CancellationToken ct)
    {
        if (ReadIdentity(frame, title, ct) is not {} id) return null;
        var offer = DevelopmentRequestIndex.Find(id.Role.Id, id.Number);
        if (offer is null) return MissingOffer<DevelopmentOrder>(id.Role.Name, id.Number);
        var progress = ReadProgress(frame, offer.Amount, ct);
        return progress.HasValue ? new(offer, progress.Value) : null;
    }

    internal SortieOrder? ReadSortie(ScreenImage frame, Roi title, CancellationToken ct, bool capture = false)
    {
        if (ReadIdentity(frame, title, ct) is not {} id) return null;
        var offer = DevelopmentRequestIndex.FindSortie(id.Role.Id, id.Number, capture);
        if (offer is null) return MissingOffer<SortieOrder>(id.Role.Name, id.Number);
        var progress = ReadProgress(frame, offer.Amount, ct);
        return progress.HasValue ? new(offer, progress.Value) : null;
    }

    private int? ReadProgress(ScreenImage frame, int amount, CancellationToken ct)
    {
        // 条件会换行，进度紧随其后；只接受分母与当前委托完全相符的一行。
        int? progress = null;
        foreach (var y in new[] { 410, 458, 506 })
        {
            var pair = UpgradeNumbers.Read(ocr, frame, new Roi(1703, y, 61, 32), true, ct, out _);
            if (!UpgradeNumbers.TryReadPair(pair, out var current, out var total) || total != amount) continue;
            if (progress.HasValue)
            {
                FailureReason = L.Text("识别到多行委托进度");
                return null;
            }
            progress = current;
        }
        if (progress is null) FailureReason = L.Format($"未读到总数为 {amount} 的委托进度");
        return progress;
    }

    internal DeliveryOffer? ReadDelivery(ScreenImage frame, Roi title, CancellationToken ct)
    {
        if (ReadIdentity(frame, title, ct) is not {} id) return null;
        if (!Deliveries.Value.TryGetValue(id.Role.Id, out var requests) || !requests.TryGetValue(id.Number, out var offer))
            return MissingOffer<DeliveryOffer>(id.Role.Name, id.Number);
        return offer with { RoleId = id.Role.Id, Number = id.Number };
    }

    private static Role? Identify(ScreenImage frame, CancellationToken ct)
    {
        using var screen = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Bgra);
        using var card = screen[new Rect(135, 195, 845, 502)];
        using var gray = new Mat();
        using var small = new Mat();
        Cv2.CvtColor(card, gray, ColorConversionCodes.BGRA2GRAY);
        Cv2.Resize(gray, small, default, .32, .32, InterpolationFlags.Area);
        using var scaled = new Mat();
        using var scores = new Mat();
        Role? best = null;
        double first = 0, second = 0;
        foreach (var role in Roles.Value)
        {
            ct.ThrowIfCancellationRequested();
            using var patch = Cv2.ImDecode(role.Portrait, ImreadModes.Grayscale);
            double similarity = 0;
            for (var side = 17; side <= 37; side++)
            {
                Cv2.Resize(patch, scaled, new Size(side, side), interpolation: InterpolationFlags.Area);
                Cv2.MatchTemplate(small, scaled, scores, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(scores, out _, out double score);
                similarity = Math.Max(similarity, score);
            }
            if (similarity > first) { second = first; first = similarity; best = role; }
            else second = Math.Max(second, similarity);
        }
        return first >= .90 && first - second >= .04 ? best : null;
    }
}

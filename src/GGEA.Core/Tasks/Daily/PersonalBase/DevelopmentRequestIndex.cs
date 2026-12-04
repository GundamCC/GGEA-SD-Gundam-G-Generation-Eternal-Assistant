using System.IO;
using System.Text.Json;
using GGEA.App.Config;

namespace GGEA.App.Tasks;

internal sealed record DevelopmentOffer(string Id, string SeriesId, string UnitId, string UnitName,
    string Template, int Amount, int Capital);
// 交付路线指定成品等级；强化基准路线由作品表生成，补开发一台，资源是否足够由执行按钮决定。
internal sealed record ProductionRoute(string SeriesId, string DiagramId, int Tab, int TabCount, int? Level, int Capital);
internal sealed record DevelopmentTarget(string UnitId, string Template, ProductionRoute Route);
internal sealed record SortieOffer(string RoleId, string Title, string SeriesId, int Amount);
internal sealed record SortieOrder(SortieOffer Offer, int Progress);
internal sealed record DevelopmentOrder(DevelopmentOffer Offer, int Progress);

/// <summary>委托指定的作品与角色所属作品分别存储。只把目标作品下可计入进度的基准单位交给开发流程。</summary>
internal static partial class DevelopmentRequestIndex
{
    private sealed record Offer(string RoleId, string Title, string Kind, string? SeriesId, int Amount, string? UnitId, int? MinimumLevel);
    private sealed record Unit(string Name, string[] SeriesIds, string Roadmap, ProductionRoute[]? DeliveryRoutes);
    private sealed record RoleLabel(string Name);
    private sealed record Catalog(Dictionary<string, Unit> Units, Dictionary<string, Offer> Offers, Dictionary<string, RoleLabel> Roles);
    private sealed record Baseline(string UnitId, string DiagramId, int Capital, Dictionary<string, int> Materials, string SeriesName);
    private static readonly Lazy<Catalog> Data = new(() => LoadFile<Catalog>("character_request_index.json"));
    private static readonly Lazy<Dictionary<string, Baseline>> Bases = new(() =>
        LoadFile<Dictionary<string, Baseline>>("series_development_bases.json"));
    private static readonly Lazy<Dictionary<(string, string), DevelopmentOffer>> Entries = new(Load);
    internal static IEnumerable<string> BaselineUnitIds => Bases.Value.Values.Select(b => b.UnitId);

    private static readonly Lazy<Dictionary<(string, int), DeliveryOffer>> SpecialDeliveries = new(LoadSpecialDeliveries);

    // 只收录委托表明确标注的带编号单机交付。活动条目与同号普通交付均不会落入此索引。
    private static Dictionary<(string, int), DeliveryOffer> LoadSpecialDeliveries()
    {
        var result = new Dictionary<(string, int), DeliveryOffer>();
        foreach (var (id, offer) in Data.Value.Offers)
        {
            if (offer.MinimumLevel is not > 0 || offer.Kind != "交付机体" ||
                offer.UnitId is null || !Data.Value.Units.TryGetValue(offer.UnitId, out var unit)) continue;
            var suffix = offer.Title.Split("的特殊委托", StringSplitOptions.None);
            if (suffix.Length != 2 || !suffix[0].StartsWith("来自", StringComparison.Ordinal) ||
                !int.TryParse(suffix[1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) || number < 1) continue;
            result.Add((offer.RoleId, number), new(offer.UnitId, unit.Name, offer.MinimumLevel.Value)
                { RoleId = offer.RoleId, Number = number, SpecialOfferId = id });
        }
        return result;
    }

    internal static DeliveryOffer? FindSpecialDelivery(string roleId, int number) =>
        SpecialDeliveries.Value.GetValueOrDefault((roleId, number));

    private static T LoadFile<T>(string name) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(
        ConfigService.ResolvePath("resources/data/" + name))) ?? throw new InvalidDataException(name);

    private static Dictionary<(string, string), DevelopmentOffer> Load()
    {
        var catalog = Data.Value;
        var entries = new Dictionary<(string, string), DevelopmentOffer>();
        foreach (var (id, offer) in catalog.Offers)
        {
            if (offer.Kind != "开发指定系列单位" || !offer.Title.StartsWith("委托开发", StringComparison.Ordinal)) continue;
            if (offer.SeriesId is null || !Bases.Value.TryGetValue(offer.SeriesId, out var basis) ||
                !catalog.Units.TryGetValue(basis.UnitId, out var unit) || !unit.SeriesIds.Contains(offer.SeriesId) ||
                offer.Amount is < 1 or > 32)
                throw new InvalidDataException($"委托 {id} 的作品、基准机体或数量无效");
            entries.Add((offer.RoleId, offer.Title), new(id, offer.SeriesId, basis.UnitId, unit.Name, unit.Roadmap, offer.Amount, basis.Capital));
        }
        return entries;
    }

    // 强化委托使用它自己的作品 ID；部分基准单位没有「交付机体」路线记录。
    internal static DevelopmentTarget? ForStrength(StrengthRequest request)
    {
        if (!Data.Value.Offers.TryGetValue(request.Offer.Id, out var offer) || offer.RoleId != request.RoleId ||
            offer.Kind != "强化指定系列单位" || offer.Amount != request.Offer.Amount || offer.SeriesId is not { } series ||
            !Bases.Value.TryGetValue(series, out var basis) ||
            !Data.Value.Units.TryGetValue(basis.UnitId, out var unit) || !unit.SeriesIds.Contains(series)) return null;
        var diagrams = DevelopmentMaps.Get(series).Diagrams;
        var diagram = diagrams.SingleOrDefault(d => d.Id == basis.DiagramId && !d.Ultimate);
        return diagram is null ? null : new(basis.UnitId, unit.Roadmap,
            new(series, diagram.Id, diagram.Tab, diagrams.Length, null, basis.Capital));
    }

    internal static string DeliveryTemplate(string unitId) => Data.Value.Units[unitId].Roadmap;

    internal static DevelopmentTarget? ForDelivery(DeliveryOffer offer, DeliveryProtection protection) =>
        DeliveryTargets(offer, protection).FirstOrDefault();

    internal static IReadOnlyList<DevelopmentTarget> DeliveryTargets(DeliveryOffer offer, DeliveryProtection protection)
    {
        var title = FormattableString.Invariant($"交付机体{offer.Number}");
        if (offer.SpecialOfferId is not null && offer != FindSpecialDelivery(offer.RoleId, offer.Number)) return [];
        var link = offer.SpecialOfferId is {} id ? Data.Value.Offers.GetValueOrDefault(id) :
            Data.Value.Offers.Values.SingleOrDefault(o => o.RoleId == offer.RoleId && o.Title == title && o.Kind == "交付机体");
        if (link is null || link.UnitId != offer.UnitId ||
            !Data.Value.Units.TryGetValue(offer.UnitId, out var unit) || unit.DeliveryRoutes is null) return [];
        return unit.DeliveryRoutes.Where(r => unit.SeriesIds.Contains(r.SeriesId) &&
            (link.SeriesId is null || link.SeriesId == r.SeriesId) &&
            r.Tab >= 1 && r.Tab <= r.TabCount && r.Level >= offer.MinimumLevel && r.Capital > 0 &&
            (!protection.ProtectHighLevel || r.Level < 60))
            .Select(route => new DevelopmentTarget(offer.UnitId, unit.Roadmap, route)).ToArray();
    }

    // 普通开发按实际分图选作品。旧资源没有节点表，或同一棋子有多条路线时，保留原有交付路线和基准机体映射。
    internal static (string SeriesId, string DiagramId)? RouteForTemplate(string path)
    {
        if (DevelopmentMaps.NativeSprite(path) is not { } sprite) return null;
        var routes = DevelopmentMaps.OrdinaryRoutes(sprite).ToArray();
        if (routes.Length == 1) return routes[0];
        var unit = Data.Value.Units.FirstOrDefault(entry =>
            GGEA.App.IO.FileSystemPaths.Comparer.Equals(Path.GetFileNameWithoutExtension(entry.Value.Roadmap), sprite));
        if (unit.Value is null) return null;
        var legacy = unit.Value.DeliveryRoutes?.FirstOrDefault(r => routes.Length == 0 || routes.Contains((r.SeriesId, r.DiagramId)));
        if (legacy is not null) return (legacy.SeriesId, legacy.DiagramId);
        var bases = Bases.Value.Where(b => b.Value.UnitId == unit.Key).Select(b => (b.Key, b.Value.DiagramId))
            .Where(b => routes.Length == 0 || routes.Contains(b)).Take(2).ToArray();
        return bases.Length == 1 ? bases[0] : null;
    }

    internal static SortieOffer? FindSortie(string roleId, int number, bool capture = false)
    {
        var title = (capture ? "夺取单位" : "请求出击") + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var offer = Data.Value.Offers.Values.SingleOrDefault(o => o.RoleId == roleId && o.Title == title &&
            o.Kind == (capture ? "夺取指定系列单位" : "完成指定系列关卡"));
        return offer is { SeriesId: not null, Amount: > 0 } ? new(roleId, title, offer.SeriesId, offer.Amount) : null;
    }

    internal static DevelopmentOffer? Find(string roleId, int number) =>
        Entries.Value.GetValueOrDefault((roleId, "委托开发" + number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}

#if DEBUG
namespace GGEA.App.Tasks;

internal sealed record DevelopmentPreviewCase(string Id, string Source, string SeriesName, string DiagramId, DevelopmentOffer Target);

internal static partial class DevelopmentRequestIndex
{
    // 同机体的不同委托分别执行。先按稳定键排序，同一种子在两个模拟器上得到同一组逐项对照。
    internal static DevelopmentPreviewCase[] PreviewCases(int seed)
    {
        var cases = new List<DevelopmentPreviewCase>();
        foreach (var (id, offer) in Data.Value.Offers.Where(e => e.Value.Kind == "开发指定系列单位"))
        {
            var basis = Bases.Value[offer.SeriesId!];
            var target = Entries.Value[(offer.RoleId, offer.Title)];
            cases.Add(new("request-" + id, Data.Value.Roles[offer.RoleId].Name + " · " + offer.Title, basis.SeriesName, basis.DiagramId, target));
        }
        foreach (var (series, basis) in Bases.Value)
        {
            var unit = Data.Value.Units[basis.UnitId];
            var target = new DevelopmentOffer("base-" + series, series, basis.UnitId, unit.Name, unit.Roadmap, 1, basis.Capital);
            cases.Add(new(target.Id, Localization.L.Text("作品基准单位"), basis.SeriesName, basis.DiagramId, target));
        }
        var result = cases.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
        new Random(seed).Shuffle(result);
        return result;
    }
}
#endif

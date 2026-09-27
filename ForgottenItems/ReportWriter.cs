using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ForgottenItems
{
    // Пишет отчёт в CSV. Разделитель «;» и UTF-8 с BOM — чтобы русский Excel сразу открыл
    // файл по столбцам и без «кракозябр».
    internal static class ReportWriter
    {
        private static readonly RefKind[] KindColumns =
            { RefKind.Source, RefKind.Dungeon, RefKind.Npc, RefKind.Link, RefKind.Check, RefKind.Mechanic, RefKind.Test };

        public static void WriteCsv(string path, IEnumerable<ItemRecord> records)
        {
            using (var w = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                var header = new List<object>
                {
                    "Вердикт", "Тип", "Имя", "Имя (англ.)", "Имя блюпринта", "GUID", "Цена", "Типовой"
                };
                header.AddRange(KindColumns.Select(k => (object)ItemRecord.KindName(k)));
                header.Add("Где упоминается (вид: блюпринт (держатель.поле))");
                w.WriteLine(Row(header));

                foreach (var r in records)
                {
                    var cells = new List<object>
                    {
                        r.Verdict, r.TypeName, r.DisplayName, r.EnglishName, r.BlueprintName, r.Guid, r.Cost,
                        r.GenericReason ?? ""
                    };
                    cells.AddRange(KindColumns.Select(k => (object)r.Count(k)));
                    cells.Add(r.RefsText(3));
                    w.WriteLine(Row(cells));
                }
            }
        }

        private static string Row(IEnumerable<object> cells) => string.Join(";", cells.Select(Escape));

        private static string Escape(object cell)
        {
            var s = cell?.ToString() ?? "";
            if (s.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0)
                s = "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}

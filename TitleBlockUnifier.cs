using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Единая рамка «Лист (Форма3)» для всех листов проекта, кроме обложки.
    /// Всегда перезагружает встроенное семейство (чтобы в проект попала актуальная доработанная версия)
    /// и переводит на него основные надписи всех существующих листов, кроме обложки.
    /// Вызывать внутри открытой транзакции.
    /// </summary>
    internal static class TitleBlockUnifier
    {
        private const string FamilyName = "Лист (Форма3)";
        private const string TypeName = "А3_А";
        private const string FileName = "Лист (Форма3).rfa";
        private const string EmbeddedResourceName = "RevitViewPlacer.TitleBlockA3.rfa";

        /// <summary>
        /// Перезагружает семейство из ресурсов плагина, переводит все листы (кроме обложки) на тип «А3_А»
        /// и возвращает этот типоразмер. Если загрузить не удалось — возвращает null.
        /// </summary>
        public static FamilySymbol? EnsureAndApply(Document doc)
        {
            try
            {
                string? path = ExtractEmbeddedRfa();
                if (path != null)
                {
                    try
                    {
                        doc.LoadFamily(path, new OverwriteOptions(), out _);
                        doc.Regenerate();
                    }
                    catch
                    {
                        // Семейство могло быть уже загружено — ищем его ниже
                    }
                }

                FamilySymbol? symbol = FindSymbol(doc);
                if (symbol == null)
                {
                    return null;
                }

                if (!symbol.IsActive)
                {
                    symbol.Activate();
                    doc.Regenerate();
                }

                ApplyToAllSheets(doc, symbol);
                return symbol;
            }
            catch
            {
                return null;
            }
        }

        public static bool IsCoverSheet(Document doc, ViewSheet sheet)
        {
            if (sheet.Name.Equals("Обложка", StringComparison.OrdinalIgnoreCase) ||
                sheet.Name.Contains("Титульн", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Element? tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstOrDefault();
            if (tb != null && doc.GetElement(tb.GetTypeId()) is FamilySymbol fs)
            {
                return fs.FamilyName.Contains("Обложк", StringComparison.OrdinalIgnoreCase) ||
                       fs.FamilyName.Contains("без надписи", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static void ApplyToAllSheets(Document doc, FamilySymbol symbol)
        {
            List<ViewSheet> sheets = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsTemplate)
                .ToList();

            foreach (ViewSheet sheet in sheets)
            {
                try
                {
                    if (IsCoverSheet(doc, sheet))
                    {
                        continue;
                    }

                    Element? tb = new FilteredElementCollector(doc, sheet.Id)
                        .OfCategory(BuiltInCategory.OST_TitleBlocks)
                        .WhereElementIsNotElementType()
                        .FirstOrDefault();

                    if (tb == null)
                    {
                        doc.Create.NewFamilyInstance(XYZ.Zero, symbol, sheet);
                    }
                    else if (tb.GetTypeId() != symbol.Id)
                    {
                        tb.ChangeTypeId(symbol.Id);
                    }

                    Element? inst = new FilteredElementCollector(doc, sheet.Id)
                        .OfCategory(BuiltInCategory.OST_TitleBlocks)
                        .WhereElementIsNotElementType()
                        .FirstOrDefault();
                    if (inst != null)
                    {
                        SetInt(inst, "Формат А", 3);
                        SetInt(inst, "Кратность", 1);
                        SetInt(inst, "Книжная ориентация", 0);
                        SetInt(inst, "Альбомная ориентация", 1);
                        SetInt(inst, "Нестандартный размер", 0);
                    }
                }
                catch
                {
                    // Пропускаем лист, на котором замена невозможна (например, заблокирован)
                }
            }
        }

        private static void SetInt(Element element, string name, int value)
        {
            Parameter? p = element.LookupParameter(name);
            if (p is { IsReadOnly: false, StorageType: StorageType.Integer })
            {
                try { p.Set(value); } catch { }
            }
        }

        private static FamilySymbol? FindSymbol(Document doc)
        {
            List<FamilySymbol> symbols = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsElementType()
                .OfType<FamilySymbol>()
                .Where(tb => tb.FamilyName.Equals(FamilyName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            return symbols.FirstOrDefault(s => s.Name.Equals(TypeName, StringComparison.OrdinalIgnoreCase))
                   ?? symbols.FirstOrDefault(s => s.Name.Contains("А3", StringComparison.OrdinalIgnoreCase))
                   ?? symbols.FirstOrDefault();
        }

        private static string? ExtractEmbeddedRfa()
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName);
            if (stream == null)
            {
                return null;
            }

            string dir = Path.Combine(Path.GetTempPath(), "RevitViewPlacer_TitleBlock");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, FileName);
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                stream.CopyTo(fs);
            }

            return path;
        }

        private sealed class OverwriteOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = true;
                return true;
            }

            public bool OnSharedFamilyFound(
                Family sharedFamily,
                bool familyInUse,
                out FamilySource source,
                out bool overwriteParameterValues)
            {
                source = FamilySource.Family;
                overwriteParameterValues = true;
                return true;
            }
        }
    }
}

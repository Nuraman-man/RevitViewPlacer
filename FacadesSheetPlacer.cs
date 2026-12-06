using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;

namespace RevitViewPlacer
{
    /// <summary>
    /// Модуль размещения фасадов на листах А3 (Форма 3, номера АР-09 … АР-12):
    /// - Находит или загружает выбранную пользователем рамку/штамп А3 (или встроенную «Лист (Форма3)»).
    /// - Находит или создаёт тип видового экрана «Заголовок вида ГОСТ» (название вида над чертежом: «Фасад 1–7 (М 1:100)»).
    /// - Центрирует фасад в рабочей области А3, не меняя масштаб вида и не пересекая штамп (185×55 мм).
    /// - Размещает ведомость отделки (ViewSchedule) на листе в свободном поле слева от штампа без пересечений.
    /// - При наличии листа визуализации ставит в углу листа аккуратную ссылку «см. лист АР-13» (GOST type A).
    /// </summary>
    public static class FacadesSheetPlacer
    {
        private const string EmbeddedTitleBlockResourceName = "RevitViewPlacer.TitleBlockA3.rfa";

        private static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        public static FamilySymbol? ResolveTitleBlockSymbol(Document doc, FacadesSettings settings, List<string> createdLog)
        {
            List<FamilySymbol> all = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsElementType()
                .OfType<FamilySymbol>()
                .ToList();

            // 1. Пользовательский выбор из WPF-настроек
            if (!string.IsNullOrWhiteSpace(settings.TitleBlockTypeName))
            {
                FamilySymbol? exact = all.FirstOrDefault(s =>
                    $"{s.FamilyName} : {s.Name}".Equals(settings.TitleBlockTypeName, StringComparison.OrdinalIgnoreCase) ||
                    s.Name.Equals(settings.TitleBlockTypeName, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }

            // 2. Ищем стандартную российскую рамку А3 Форма 3 в проекте
            FamilySymbol? form3 = all.FirstOrDefault(s =>
                (s.FamilyName.Contains("Форма3", StringComparison.OrdinalIgnoreCase) ||
                 s.FamilyName.Contains("Форма 3", StringComparison.OrdinalIgnoreCase)) &&
                (s.Name.Contains("А3", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("A3", StringComparison.OrdinalIgnoreCase)));
            if (form3 != null) return form3;

            FamilySymbol? anyA3 = all.FirstOrDefault(s =>
                s.Name.Contains("А3_А", StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains("А3", StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains("A3", StringComparison.OrdinalIgnoreCase));
            if (anyA3 != null) return anyA3;

            // 3. Загружаем встроенное в плагин семейство «Лист (Форма3).rfa»
            FamilySymbol? embedded = TryLoadEmbeddedTitleBlockA3(doc);
            if (embedded != null)
            {
                createdLog.Add($"Загружена основная надпись А3 «{embedded.FamilyName} : {embedded.Name}»");
                return embedded;
            }

            return all.FirstOrDefault();
        }

        private static FamilySymbol? TryLoadEmbeddedTitleBlockA3(Document doc)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using Stream? stream = asm.GetManifestResourceStream(EmbeddedTitleBlockResourceName);
                if (stream == null) return null;

                string tmpPath = Path.Combine(Path.GetTempPath(), "RevitViewPlacer_TitleBlockA3.rfa");
                using (FileStream fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(fs);
                }

                doc.LoadFamily(tmpPath, new SilentOverwriteLoadOptions(), out _);
                doc.Regenerate();

                return new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .WhereElementIsElementType()
                    .OfType<FamilySymbol>()
                    .FirstOrDefault(s =>
                        s.Name.Contains("А3_А", StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains("А3", StringComparison.OrdinalIgnoreCase) ||
                        s.FamilyName.Contains("Форма3", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Находит или создаёт копированием тип видового экрана «Заголовок вида ГОСТ» (из настроек),
        /// назначает российское семейство заголовка вида (Название вида.rfa) и скрывает американскую длинную линию.
        /// </summary>
        public static ElementType? GetOrCreateGostViewportType(
            Document doc,
            FacadesSettings settings,
            List<string> createdLog)
        {
            List<ElementType> vpTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(ElementType))
                .Cast<ElementType>()
                .Where(et => et.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_LABEL_TAG) != null)
                .ToList();

            string targetName = settings.ViewTitleTypeName.Trim();
            ElementType? target = vpTypes.FirstOrDefault(et => et.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));

            if (target == null)
            {
                ElementType? baseType = vpTypes.FirstOrDefault();
                if (baseType == null) return null;

                try
                {
                    target = baseType.Duplicate(targetName);
                    if (target != null)
                    {
                        createdLog.Add($"Создан тип видового экрана «{targetName}»");
                    }
                }
                catch
                {
                    target = baseType;
                }
            }

            if (target != null)
            {
                ConfigureGostViewportType(doc, target);
            }

            return target;
        }

        private static void ConfigureGostViewportType(Document doc, ElementType vpType)
        {
            // Показываем заголовок вида, но убираем американскую горизонтальную черту на всю ширину вида
            try
            {
                Parameter? showLabel = vpType.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_LABEL);
                if (showLabel is { IsReadOnly: false }) showLabel.Set(1);
            }
            catch { }

            try
            {
                Parameter? showExt = vpType.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_EXTENSION_LINE);
                if (showExt is { IsReadOnly: false }) showExt.Set(0);
            }
            catch { }

            // Ищем или подгружаем российское семейство «Название вида.rfa» из папки Annotations\
            try
            {
                FamilySymbol? rusTitleSym = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_ViewportLabel)
                    .WhereElementIsElementType()
                    .OfType<FamilySymbol>()
                    .FirstOrDefault(s =>
                        s.FamilyName.Contains("Название вида", StringComparison.OrdinalIgnoreCase) ||
                        s.FamilyName.Contains("ГОСТ", StringComparison.OrdinalIgnoreCase) ||
                        s.FamilyName.Contains("Заголовок", StringComparison.OrdinalIgnoreCase));

                if (rusTitleSym == null)
                {
                    string? rootDir = GostAnnotationsManager.ResolveAnnotationsRootDir();
                    if (!string.IsNullOrWhiteSpace(rootDir))
                    {
                        string rfaPath = Path.Combine(rootDir, "Название вида.rfa");
                        if (File.Exists(rfaPath) && doc.LoadFamily(rfaPath, out Family fam) && fam != null)
                        {
                            ElementId? id = fam.GetFamilySymbolIds().FirstOrDefault();
                            if (id != null && doc.GetElement(id) is FamilySymbol loaded)
                                rusTitleSym = loaded;
                        }
                    }
                }

                if (rusTitleSym != null)
                {
                    Parameter? labelTagParam = vpType.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_LABEL_TAG);
                    if (labelTagParam is { IsReadOnly: false })
                        labelTagParam.Set(rusTitleSym.Id);
                }
            }
            catch { }
        }

        /// <summary>
        /// Размещает фасад на листе А3 (АР-09 .. АР-12), центрируя по рабочей области без изменения масштаба
        /// и без пересечения штампа, заполняет штамп, при необходимости размещает ведомость отделки
        /// и добавляет ссылку на лист визуализации («см. лист АР-13»).
        /// </summary>
        public static ViewSheet? PlaceFacadeOnA3Sheet(
            Document doc,
            ViewSection facade,
            FacadePlanSpec spec,
            FacadeModelAnalysis analysis,
            int facadeIndex,
            FamilySymbol titleBlockSymbol,
            ElementType? gostViewportType,
            ViewSchedule? finishSchedule,
            TextNoteType? titleTextType,
            TextNoteType? bodyTextType,
            GostStampData stampData,
            FacadesSettings settings)
        {
            string sheetNumber = $"{settings.SheetNumberPrefix.Trim()}{settings.FirstSheetNumber + facadeIndex:00}";

            // 1. Ищем существующий лист по номеру или по уже размещённому данному фасаду (0 дублей при повторном запуске!)
            ViewSheet? sheet = FindExistingSheetForFacade(doc, facade.Id, sheetNumber);
            if (sheet == null)
            {
                if (!titleBlockSymbol.IsActive) titleBlockSymbol.Activate();
                sheet = ViewSheet.Create(doc, titleBlockSymbol.Id);
                TrySetSheetNumberSafe(doc, sheet, sheetNumber);
            }

            // Синхронизируем название листа и заголовок над фасадом строго по реальным осям, отмеченным на этом виде слева направо
            string verifiedFacadeTitle = spec.ViewName;
            if (SheetLayoutEngine.TryGetViewExtremeAxesLeftToRight(doc, facade, out string leftAx, out string rightAx))
            {
                verifiedFacadeTitle = leftAx.Equals(rightAx, StringComparison.OrdinalIgnoreCase)
                    ? $"Фасад по оси {leftAx}"
                    : $"Фасад в осях {leftAx}–{rightAx}";
            }

            try { sheet.Name = verifiedFacadeTitle; } catch { }
            try
            {
                Parameter? titleOnSheet = facade.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                if (titleOnSheet is { IsReadOnly: false })
                {
                    titleOnSheet.Set($"{verifiedFacadeTitle} (М 1:{facade.Scale})");
                }
            }
            catch { }

            // Настраиваем А3 альбомную и заполняем штамп ГОСТ (Форма 3)
            GostStampHelper.ConfigureTitleBlockInstanceA3(doc, sheet);
            GostStampHelper.ApplyGostStampToSheet(doc, sheet, stampData);
            doc.Regenerate();

            // 2. Убеждаемся, что вид не размещён на ДРУГОМ листе, и получаем или создаём его Viewport на текущем листе
            Viewport? vp = FindOrCreateViewportOnSheet(doc, sheet, facade, out bool reusedExisting);
            if (vp == null) return sheet;

            if (gostViewportType != null)
            {
                try { vp.ChangeTypeId(gostViewportType.Id); } catch { }
            }

            // ВАЖНО: масштаб на листе берётся из вида, вручную масштаб здесь НЕ меняем!
            doc.Regenerate();

            // 3. Вычисляем рабочую область листа А3 (420×297 мм, рамка 20/5/5/5 мм, штамп 185×55 мм справа снизу)
            (double origX, double origY) = SheetLayoutEngine.GetSheetOriginFt(doc, sheet);

            double workLeftX = origX + MmToFeet(SheetLayoutEngine.MarginLeftMm + 6.0);
            double workRightX = origX + MmToFeet(SheetLayoutEngine.SheetWidthMm - SheetLayoutEngine.MarginRightMm - 6.0);
            double workTopY = origY + MmToFeet(SheetLayoutEngine.SheetHeightMm - SheetLayoutEngine.MarginTopMm - 14.0);
            double stampTopY = origY + MmToFeet(SheetLayoutEngine.MarginBottomMm + SheetLayoutEngine.StampHeightMm + 6.0); // 66 мм от низа
            double workBotNoStampY = origY + MmToFeet(SheetLayoutEngine.MarginBottomMm + 8.0);
            double stampLeftX = origX + MmToFeet(SheetLayoutEngine.SheetWidthMm - SheetLayoutEngine.MarginRightMm - SheetLayoutEngine.StampWidthMm - 4.0); // ~226 мм

            // Целевой центр рабочей области НАД штампом (гарантированно не пересекает штамп 185×55 мм!)
            double targetCenterX = (workLeftX + workRightX) * 0.5;
            double targetCenterY = (stampTopY + workTopY) * 0.5;

            Outline? vpBox = vp.GetBoxOutline();
            if (vpBox != null)
            {
                double vpW = vpBox.MaximumPoint.X - vpBox.MinimumPoint.X;
                double vpH = vpBox.MaximumPoint.Y - vpBox.MinimumPoint.Y;
                double availHAboveStamp = workTopY - stampTopY;

                // Если фасад с запасами по высоте немного выше зоны над штампом, но по ширине левее штампа -> чуть смещаем,
                // а если он шире — прижимаем верхний край к workTopY, чтобы нижний край не залез на штамп!
                if (vpH > availHAboveStamp)
                {
                    targetCenterY = workTopY - (vpH * 0.5);
                    if (targetCenterY - (vpH * 0.5) < stampTopY && (targetCenterX + (vpW * 0.5)) > stampLeftX)
                    {
                        // Поднимаем строго над штампом, чтобы штамп всегда оставался чистым
                        targetCenterY = stampTopY + (vpH * 0.5);
                    }
                    else if (targetCenterY - (vpH * 0.5) < workBotNoStampY)
                    {
                        targetCenterY = workBotNoStampY + (vpH * 0.5);
                    }
                }

                // Не вылезаем за левую/правую рамку листа А3
                double minCenterX = workLeftX + (vpW * 0.5);
                double maxCenterX = workRightX - (vpW * 0.5);
                if (minCenterX <= maxCenterX)
                {
                    targetCenterX = Math.Max(minCenterX, Math.Min(maxCenterX, targetCenterX));
                }
            }

            try
            {
                vp.SetBoxCenter(new XYZ(targetCenterX, targetCenterY, 0.0));
                doc.Regenerate();
            }
            catch { }

            // 4. Переносим штатный заголовок «Заголовок вида ГОСТ» НАД чертежом по центру по ГОСТ 21.501
            try
            {
                Outline? finalBox = vp.GetBoxOutline();
                if (finalBox != null)
                {
                    double vpW = finalBox.MaximumPoint.X - finalBox.MinimumPoint.X;
                    double vpH = finalBox.MaximumPoint.Y - finalBox.MinimumPoint.Y;
                    // LabelOffset задаётся относительно нижнего левого угла BoxOutline видового экрана!
                    vp.LabelOffset = new XYZ(Math.Max(0.0, (vpW * 0.5) - MmToFeet(28.0)), vpH + MmToFeet(3.5), 0.0);
                }
            }
            catch { }

            // 5. На первом листе фасадов размещаем «Ведомость отделки фасадов» в свободном кармане слева от штампа (24..222 мм × 8..58 мм)
            if (facadeIndex == 0 && finishSchedule != null && settings.CreateFinishSchedule)
            {
                PlaceFinishScheduleOnSheet(doc, sheet, finishSchedule, origX, origY);
            }

            // 6. Ссылка на лист визуализации («см. лист АР-13») в верхнем правом углу листа, если лист визуализации найден/задан
            string visSheet = !string.IsNullOrWhiteSpace(settings.VisualizationSheetNumber)
                ? settings.VisualizationSheetNumber.Trim()
                : analysis.DetectedVisualizationSheetNumber.Trim();

            if (settings.AddVisualizationSheetRef && !string.IsNullOrWhiteSpace(visSheet) && bodyTextType != null)
            {
                PlaceVisualizationReferenceNote(doc, sheet, visSheet, origX, origY, bodyTextType);
            }

            _ = reusedExisting;
            _ = titleTextType;
            return sheet;
        }

        private static ViewSheet? FindExistingSheetForFacade(Document doc, ElementId facadeViewId, string targetSheetNumber)
        {
            List<ViewSheet> sheets = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsTemplate)
                .ToList();

            // Сначала ищем лист, на котором уже размещён этот фасад
            foreach (ViewSheet s in sheets)
            {
                try
                {
                    if (s.GetAllPlacedViews().Contains(facadeViewId))
                        return s;
                }
                catch { }
            }

            // Иначе ищем лист с тем же номером (например АР-09)
            return sheets.FirstOrDefault(s => s.SheetNumber.Equals(targetSheetNumber, StringComparison.OrdinalIgnoreCase));
        }

        private static Viewport? FindOrCreateViewportOnSheet(
            Document doc,
            ViewSheet sheet,
            ViewSection facade,
            out bool reusedExisting)
        {
            reusedExisting = false;

            // Проверяем, не размещён ли фасад уже на этом листе
            foreach (ElementId vpId in sheet.GetAllViewports())
            {
                if (doc.GetElement(vpId) is Viewport existingVp && existingVp.ViewId == facade.Id)
                {
                    reusedExisting = true;
                    return existingVp;
                }
            }

            // Если фасад был на другом листе — снимаем старый Viewport, чтобы перенести без ошибки Revit
            foreach (ViewSheet other in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                if (other.Id == sheet.Id || other.IsTemplate) continue;
                foreach (ElementId vpId in other.GetAllViewports())
                {
                    if (doc.GetElement(vpId) is Viewport otherVp && otherVp.ViewId == facade.Id)
                    {
                        try { doc.Delete(otherVp.Id); } catch { }
                        break;
                    }
                }
            }

            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, facade.Id))
            {
                return null;
            }

            try
            {
                return Viewport.Create(doc, sheet.Id, facade.Id, XYZ.Zero);
            }
            catch
            {
                return null;
            }
        }

        private static void PlaceFinishScheduleOnSheet(
            Document doc,
            ViewSheet sheet,
            ViewSchedule finishSchedule,
            double origX,
            double origY)
        {
            // Проверяем, не размещена ли уже эта ведомость на данном листе (0 дублей при повторном запуске!)
            bool alreadyPlaced = new FilteredElementCollector(doc, sheet.Id)
                .OfClass(typeof(ScheduleSheetInstance))
                .Cast<ScheduleSheetInstance>()
                .Any(ssi => ssi.ScheduleId == finishSchedule.Id);

            if (alreadyPlaced) return;

            try
            {
                // Размещаем в свободной зоне слева от штампа Форма 3 (X = 25 мм, верх таблицы Y = 58 мм, ширина таблицы ~142 мм < 200 мм!)
                XYZ pos = new XYZ(
                    origX + MmToFeet(SheetLayoutEngine.MarginLeftMm + 5.0),
                    origY + MmToFeet(SheetLayoutEngine.MarginBottomMm + SheetLayoutEngine.StampHeightMm - 2.0),
                    0.0);
                ScheduleSheetInstance.Create(doc, sheet.Id, finishSchedule.Id, pos);
            }
            catch { }
        }

        private static void PlaceVisualizationReferenceNote(
            Document doc,
            ViewSheet sheet,
            string visSheetNumber,
            double origX,
            double origY,
            TextNoteType bodyTextType)
        {
            // Удаляем прошлую ссылку на визуализацию на этом листе (0 дублей!)
            List<ElementId> oldRefs = new FilteredElementCollector(doc, sheet.Id)
                .OfClass(typeof(TextNote))
                .Cast<TextNote>()
                .Where(tn => (tn.Text ?? string.Empty).Trim().StartsWith("см. лист ", StringComparison.OrdinalIgnoreCase))
                .Select(tn => tn.Id)
                .ToList();

            if (oldRefs.Count > 0)
            {
                try { doc.Delete(oldRefs); } catch { }
            }

            try
            {
                XYZ cornerPt = new XYZ(
                    origX + MmToFeet(SheetLayoutEngine.SheetWidthMm - SheetLayoutEngine.MarginRightMm - 6.0),
                    origY + MmToFeet(SheetLayoutEngine.SheetHeightMm - SheetLayoutEngine.MarginTopMm - 4.0),
                    0.0);

                TextNote tn = TextNote.Create(doc, sheet.Id, cornerPt, $"см. лист {visSheetNumber}", new TextNoteOptions
                {
                    TypeId = bodyTextType.Id,
                    HorizontalAlignment = HorizontalTextAlignment.Right
                });
                FacadesAnnotationsEngine.TagFacadeElement(tn, "VIS_REF");
            }
            catch { }
        }

        private static void TrySetSheetNumberSafe(Document doc, ViewSheet sheet, string desiredNumber)
        {
            HashSet<string> used = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => s.Id != sheet.Id)
                .Select(s => s.SheetNumber ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            string cand = desiredNumber;
            int suffix = 1;
            while (used.Contains(cand)) cand = $"{desiredNumber}.{suffix++}";
            try { sheet.SheetNumber = cand; } catch { }
        }

        private sealed class SilentOverwriteLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Family;
                overwriteParameterValues = false;
                return true;
            }
        }
    }
}

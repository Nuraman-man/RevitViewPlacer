using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace RevitViewPlacer
{
    /// <summary>
    /// Элемент высотной отметки по ГОСТ 21.101-97 (Форма 1).
    /// </summary>
    public sealed record GostElevationItem(
        double ElevationFt,
        string FormattedMeters,
        string Label,
        int Priority = 0);

    /// <summary>
    /// Элемент координационной оси для проекции на фасад/разрез.
    /// </summary>
    public sealed record GostGridItem(
        double U,
        string Name);

    /// <summary>
    /// Профессиональный стилизатор архитектурных видов здания по ГОСТ 21.501-93, ГОСТ 21.101-97 и СН РК.
    /// Все аннотационные элементы вычерчиваются непосредственно ВНУТРИ самого вида (ViewSection):
    /// 1. Приведение графики к СПДС (HLR, Fine, отключение фона и теней, скрытие шума).
    /// 2. Координационные оси внизу чертежа в кружках Ø8 мм с цепочкой габаритных размеров.
    /// 3. Нормативная линия земли с диагональной штриховкой грунта под углом 45°.
    /// 4. Двусторонняя цепочка наружных высотных отметок (слева и справа).
    /// 5. Высотные отметки конька кровли и дымовой трубы в верхней точке фасада/разреза.
    /// 6. Для разрезов: внутренние отметки на плитах перекрытий (±0.000, +3.300), вертикальные цепочки высот этажей
    ///    и выноски многослойных конструкций («этажерки» пирогов кровли и полов по ГОСТ 21.501-93 Форма 4).
    /// 7. Автоматическая подрезка CropBox без видимой рамки.
    /// </summary>
    public static class ViewGostStyler
    {
        private const double MmToFeet = 1.0 / 304.8;
        private const string GostAnnotationComment = "GOST_MARK";
        private const string GostGroundComment = "GOST_GROUND";

        public const string GostLineSubcategoryName = "АР_ГОСТ_Линии";
        public const string GostGroundSubcategoryName = "АР_ГОСТ_Линии_Широкие";
        public const string GostAxisSubcategoryName = "АР_ГОСТ_Оси";

        private static readonly Guid GostStorageGuid = new Guid("4A7E004B-3D40-410E-9218-E16DF77579F2");
        private static Schema? _gostSchema;

        private static Schema GetOrCreateGostSchema()
        {
            if (_gostSchema != null) return _gostSchema;
            _gostSchema = Schema.Lookup(GostStorageGuid);
            if (_gostSchema == null)
            {
                SchemaBuilder builder = new SchemaBuilder(GostStorageGuid);
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.SetSchemaName("GostAnnotationMarker");
                builder.AddSimpleField("Tag", typeof(string));
                _gostSchema = builder.Finish();
            }
            return _gostSchema;
        }

        public static GraphicsStyle? GetOrCreateGostLineStyle(Document doc, string name, byte r, byte g, byte b, int weight)
        {
            try
            {
                Category linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                foreach (Category subCat in linesCat.SubCategories)
                {
                    if (subCat.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        return subCat.GetGraphicsStyle(GraphicsStyleType.Projection);
                    }
                }

                Category newSubCat = doc.Settings.Categories.NewSubcategory(linesCat, name);
                newSubCat.LineColor = new Color(r, g, b);
                newSubCat.SetLineWeight(weight, GraphicsStyleType.Projection);
                return newSubCat.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Главный метод: полностью приводит архитектурный вид в порядок по ГОСТ РК и СН РК.
        /// </summary>
        public static void PrepareArchitecturalViewForGost(
            Document doc,
            View view,
            BoundingBoxXYZ? buildingWorldBox)
        {
            if (view.IsTemplate) return;

            // 1. Отключаем блокирующий шаблон вида, если он мешает настройке графики
            if (view.ViewTemplateId != ElementId.InvalidElementId)
            {
                try { view.ViewTemplateId = ElementId.InvalidElementId; } catch { }
            }

            // 2. Настраиваем четкую СПДС графику и скрываем визуальный шум
            ApplyGraphicDisplayAndClutterRemoval(doc, view);

            // 3. Вычисляем габариты здания, если не переданы
            BoundingBoxXYZ? bbox = buildingWorldBox ?? SheetLayoutEngine.ComputeBuildingWorldBoundingBox(doc);
            if (bbox == null) return;

            // Для архитектурных разрезов используем полноценный движок ГОСТ 21.501
            // (шаблон «АР Разрез ЭП», штриховки материалов, нативные оси/уровни с разведением, размеры, RoomTag, многослойные составы)
            if (view is ViewSection secForGost && view.ViewType == ViewType.Section)
            {
                GostGridManager.RenumberExistingGridsByGost(doc, bbox);
                SectionGostEngine.FormatSingleSectionInExistingTransaction(doc, secForGost, bbox);
                return;
            }

            // Приводим маркировку существующих осей к ГОСТ (1, 2, 3... слева направо, А, Б, В... снизу вверх),
            // скрываем лишние/неиспользуемые оси на виде и оформляем кружки и размерные цепочки осей
            GostGridManager.RenumberExistingGridsByGost(doc, bbox);
            GostGridManager.HideUnusedGridsInView(doc, view, bbox);

            // 4. Оформление разрезов и фасадов (высотные отметки, оси, пироги и земля внутри вида)
            if (view is ViewSection viewSection && viewSection.ViewType is ViewType.Elevation or ViewType.Section)
            {
                // Ограничиваем секущую глубину (FarClip), чтобы далекие объекты генплана не просвечивали
                ConfigureFarClip(viewSection);

                // Очищаем старые аннотации плагина в виде (для 100% идемпотентности)
                CleanPreviousGostAnnotations(doc, viewSection);

                // Вычерчиваем все элементы ГОСТ оформления внутри вида
                DecorateSectionOrElevationView(doc, viewSection, bbox);
            }
            else if (view.ViewType == ViewType.FloorPlan)
            {
                // Если в проекте вообще нет координационных осей, подрезаем CropBox по габаритам здания
                bool hasAnyGrids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).GetElementCount() > 0;
                if (!hasAnyGrids && view.CropBox != null)
                {
                    SheetLayoutEngine.FitViewCropBoxToWorldBox(view, bbox, 1800.0);
                }
            }
        }

        /// <summary>
        /// Настраивает графический СПДС режим по ГОСТ и скрывает все категории визуального мусора.
        /// </summary>
        private static void ApplyGraphicDisplayAndClutterRemoval(Document doc, View view)
        {
            // ГОСТ: Режим «Скрытые линии» (черно-белый рабочий чертеж), высокая детализация
            try { view.DisplayStyle = DisplayStyle.HLR; } catch { }
            try { view.DetailLevel = ViewDetailLevel.Fine; } catch { }

            // Отключаем фон (небо/градиент)
            try
            {
                view.SetBackground(null);
            }
            catch { }

            // Отключаем тени
            try
            {
                view.SunAndShadowSettings.Visible = false;
            }
            catch { }

            // Включаем подрезку, но скрываем саму прямоугольную рамку подрезки на листе
            try
            {
                view.CropBoxActive = true;
                view.CropBoxVisible = false;
            }
            catch { }

            // Включаем аннотационную подрезку
            try
            {
                Parameter? annotCrop = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                if (annotCrop is { IsReadOnly: false })
                {
                    annotCrop.Set(1);
                }
            }
            catch { }

            // Скрываем категории визуального шума
            BuiltInCategory[] categoriesToHide =
            [
                BuiltInCategory.OST_SharedBasePoint,      // Точка съемки
                BuiltInCategory.OST_ProjectBasePoint,    // Базовая точка проекта
                BuiltInCategory.OST_Cameras,             // Камеры
                BuiltInCategory.OST_CLines,              // Опорные плоскости
                BuiltInCategory.OST_VolumeOfInterest,    // Области видимости (Scope Boxes)
                BuiltInCategory.OST_Site,                // Генплан
                BuiltInCategory.OST_Planting,            // Озеленение генплана
                BuiltInCategory.OST_Toposolid,           // Топосолиды
                BuiltInCategory.OST_Topography,          // Топография
                BuiltInCategory.OST_ElevationMarks,      // Маркеры фасадов
                BuiltInCategory.OST_Callouts,            // Выноски
                BuiltInCategory.OST_Viewers              // Вьюеры
            ];

            foreach (BuiltInCategory cat in categoriesToHide)
            {
                try
                {
                    ElementId catId = new ElementId(cat);
                    if (view.CanCategoryBeHidden(catId))
                    {
                        view.SetCategoryHidden(catId, true);
                    }
                }
                catch { }
            }

            // На фасадах и разрезах скрываем родные оси, размеры, уровни (чтобы синие кружки Revit не налезали на наши ГОСТ-отметки!)
            // и маркеры других разрезов (чтобы синие линии разрезов не перечёркивали чертёж)
            if (view.ViewType is ViewType.Elevation or ViewType.Section)
            {
                BuiltInCategory[] sectionElevHideCats =
                [
                    BuiltInCategory.OST_Grids,
                    BuiltInCategory.OST_Dimensions,
                    BuiltInCategory.OST_Levels,
                    BuiltInCategory.OST_Sections
                ];

                foreach (BuiltInCategory cat in sectionElevHideCats)
                {
                    try
                    {
                        ElementId catId = new ElementId(cat);
                        if (view.CanCategoryBeHidden(catId))
                        {
                            view.SetCategoryHidden(catId, true);
                        }
                    }
                    catch { }
                }
            }

            // На разрезах дополнительно скрываем маркеры фасадов и настраиваем выразительный контур и заливку сечения
            if (view.ViewType == ViewType.Section)
            {
                try
                {
                    ElementId elevCatId = new ElementId(BuiltInCategory.OST_Elev);
                    if (view.CanCategoryBeHidden(elevCatId))
                    {
                        view.SetCategoryHidden(elevCatId, true);
                    }
                }
                catch { }

                ApplySectionCutGraphicOverrides(doc, view);
            }

            // Скрываем перекрытия благоустройства генплана
            try
            {
                List<ElementId> siteFloors = new FilteredElementCollector(doc, view.Id)
                    .OfCategory(BuiltInCategory.OST_Floors)
                    .WhereElementIsNotElementType()
                    .Where(e => SheetLayoutEngine.IsSitePlanElement(doc, e))
                    .Select(e => e.Id)
                    .ToList();

                if (siteFloors.Count > 0)
                {
                    List<ElementId> hideable = siteFloors.Where(id => doc.GetElement(id) is { } el && el.CanBeHidden(view)).ToList();
                    if (hideable.Count > 0)
                    {
                        view.HideElements(hideable);
                    }
                }
            }
            catch { }

            // Скрываем DirectShape элементы генплана (деревья, фонари, скамейки, бордюры)
            try
            {
                List<ElementId> siteDs = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(DirectShape))
                    .WhereElementIsNotElementType()
                    .Where(e => SheetLayoutEngine.IsSitePlanElement(doc, e))
                    .Select(e => e.Id)
                    .ToList();

                if (siteDs.Count > 0)
                {
                    List<ElementId> hideableDs = siteDs.Where(id => doc.GetElement(id) is { } el && el.CanBeHidden(view)).ToList();
                    if (hideableDs.Count > 0)
                    {
                        view.HideElements(hideableDs);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Ограничивает глубину видимости разреза/фасада, чтобы разрез не засорялся фоном.
        /// </summary>
        private static void ConfigureFarClip(ViewSection viewSection)
        {
            try
            {
                if (viewSection.ViewType == ViewType.Elevation)
                {
                    // Для фасадов: глубина обзора никогда не должна обрезать фасад здания!
                    // Устанавливаем запас 500 метров и отключаем принудительную секущую плоскость (No Clip)
                    Parameter? farClipOffset = viewSection.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                    if (farClipOffset is { IsReadOnly: false })
                    {
                        double curVal = farClipOffset.AsDouble();
                        if (curVal < 100000.0 * MmToFeet)
                        {
                            farClipOffset.Set(500000.0 * MmToFeet); // 500 метров
                        }
                    }

                    Parameter? farClipActive = viewSection.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR);
                    if (farClipActive is { IsReadOnly: false })
                    {
                        farClipActive.Set(0);
                    }
                }
                else
                {
                    // Для разрезов: включаем дальнее отсечение и сохраняем нормальную глубину (исправляем только < 1.5 м!)
                    Parameter? farClipActive = viewSection.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR);
                    if (farClipActive is { IsReadOnly: false } && farClipActive.AsInteger() == 0)
                    {
                        farClipActive.Set(1); // Подрезка без линии
                    }

                    Parameter? farClipOffset = viewSection.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                    if (farClipOffset is { IsReadOnly: false })
                    {
                        double curVal = farClipOffset.AsDouble();
                        if (curVal < 1500.0 * MmToFeet)
                        {
                            farClipOffset.Set(15000.0 * MmToFeet); // 15 метров по умолчанию, если было сплющено
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Настраивает выразительную СПДС-графику разреза по ГОСТ 2.303 / ГОСТ 21.501:
        /// жирные линии контура сечения для несущих конструкций, тонкие линии дальнего плана,
        /// и полутона (Halftone) для мебели/оборудования на заднем плане.
        /// </summary>
        private static void ApplySectionCutGraphicOverrides(Document doc, View sectionView)
        {
            try
            {
                FillPatternElement? solidFill = new FilteredElementCollector(doc)
                    .OfClass(typeof(FillPatternElement))
                    .Cast<FillPatternElement>()
                    .FirstOrDefault(fp =>
                    {
                        try { return fp.GetFillPattern().IsSolidFill; }
                        catch { return false; }
                    });

                // Колонны и ригели — сплошная чёрная заливка
                OverrideGraphicSettings blackFrameOgs = new OverrideGraphicSettings();
                blackFrameOgs.SetCutLineWeight(4);
                blackFrameOgs.SetProjectionLineWeight(2);
                if (solidFill != null)
                {
                    try
                    {
                        blackFrameOgs.SetCutForegroundPatternId(solidFill.Id);
                        blackFrameOgs.SetCutForegroundPatternColor(new Color(0, 0, 0));
                        blackFrameOgs.SetCutForegroundPatternVisible(true);
                        blackFrameOgs.SetSurfaceForegroundPatternId(solidFill.Id);
                        blackFrameOgs.SetSurfaceForegroundPatternColor(new Color(0, 0, 0));
                        blackFrameOgs.SetSurfaceForegroundPatternVisible(true);
                    }
                    catch { }
                }

                foreach (BuiltInCategory cat in new[]
                {
                    BuiltInCategory.OST_StructuralFraming,
                    BuiltInCategory.OST_StructuralColumns,
                    BuiltInCategory.OST_Columns
                })
                {
                    try
                    {
                        ElementId catId = new ElementId(cat);
                        if (sectionView.IsCategoryOverridable(catId))
                            sectionView.SetCategoryOverrides(catId, blackFrameOgs);
                    }
                    catch { }
                }

                // Полы (перекрытия), кровля и потолок — серая заливка, как у кровли
                OverrideGraphicSettings graySlabRoofOgs = new OverrideGraphicSettings();
                graySlabRoofOgs.SetCutLineWeight(2);
                graySlabRoofOgs.SetProjectionLineWeight(1);
                if (solidFill != null)
                {
                    try
                    {
                        graySlabRoofOgs.SetCutForegroundPatternId(solidFill.Id);
                        graySlabRoofOgs.SetCutForegroundPatternColor(new Color(155, 155, 155));
                        graySlabRoofOgs.SetCutForegroundPatternVisible(true);
                    }
                    catch { }
                }
                graySlabRoofOgs.SetSurfaceTransparency(35);

                foreach (BuiltInCategory cat in new[]
                {
                    BuiltInCategory.OST_Floors,
                    BuiltInCategory.OST_Roofs,
                    BuiltInCategory.OST_Ceilings
                })
                {
                    try
                    {
                        ElementId catId = new ElementId(cat);
                        if (sectionView.IsCategoryOverridable(catId))
                            sectionView.SetCategoryOverrides(catId, graySlabRoofOgs);
                    }
                    catch { }
                }

                // Пол 1-го этажа красим в сплошной чёрный вместе с колоннами и ригелями
                SectionGostEngine.ApplyBlackFirstFloorSlabOverrides(doc, sectionView);

                // Стены, фундамент, лестницы — жирный контур сечения без сплошной чёрной заливки
                OverrideGraphicSettings contourOgs = new OverrideGraphicSettings();
                contourOgs.SetCutLineWeight(4);
                contourOgs.SetProjectionLineWeight(1);

                foreach (BuiltInCategory cat in new[]
                {
                    BuiltInCategory.OST_Walls,
                    BuiltInCategory.OST_StructuralFoundation,
                    BuiltInCategory.OST_Stairs
                })
                {
                    try
                    {
                        ElementId catId = new ElementId(cat);
                        if (sectionView.IsCategoryOverridable(catId))
                            sectionView.SetCategoryOverrides(catId, contourOgs);
                    }
                    catch { }
                }

                BuiltInCategory[] backgroundHalftoneCats =
                [
                    BuiltInCategory.OST_Furniture,
                    BuiltInCategory.OST_FurnitureSystems,
                    BuiltInCategory.OST_PlumbingFixtures,
                    BuiltInCategory.OST_SpecialityEquipment,
                    BuiltInCategory.OST_Casework
                ];

                OverrideGraphicSettings halftoneOgs = new OverrideGraphicSettings();
                halftoneOgs.SetHalftone(true);
                halftoneOgs.SetProjectionLineWeight(1);

                foreach (BuiltInCategory cat in backgroundHalftoneCats)
                {
                    try
                    {
                        ElementId catId = new ElementId(cat);
                        if (sectionView.IsCategoryOverridable(catId))
                        {
                            sectionView.SetCategoryOverrides(catId, halftoneOgs);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static GraphicsStyle? GetOrCreateGostAxisLineStyle(Document doc)
        {
            try
            {
                Category linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                Category? axisCat = null;
                foreach (Category subCat in linesCat.SubCategories)
                {
                    if (subCat.Name.Equals(GostAxisSubcategoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        axisCat = subCat;
                        break;
                    }
                }

                if (axisCat == null)
                {
                    axisCat = doc.Settings.Categories.NewSubcategory(linesCat, GostAxisSubcategoryName);
                    axisCat.LineColor = new Color(115, 115, 115);
                    axisCat.SetLineWeight(1, GraphicsStyleType.Projection);

                    LinePatternElement? dashDot = new FilteredElementCollector(doc)
                        .OfClass(typeof(LinePatternElement))
                        .Cast<LinePatternElement>()
                        .FirstOrDefault(lp =>
                            lp.Name.Contains("Штрихпунктир", StringComparison.OrdinalIgnoreCase) ||
                            lp.Name.Contains("Осев", StringComparison.OrdinalIgnoreCase) ||
                            lp.Name.Contains("Center", StringComparison.OrdinalIgnoreCase) ||
                            lp.Name.Contains("Dash Dot", StringComparison.OrdinalIgnoreCase) ||
                            lp.Name.Contains("Dash-Dot", StringComparison.OrdinalIgnoreCase));

                    if (dashDot != null)
                    {
                        try { axisCat.SetLinePatternId(dashDot.Id, GraphicsStyleType.Projection); } catch { }
                    }
                }

                return axisCat.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Вычерчивает полный комплект ГОСТ-элементов ВНУТРИ видового пространства разреза или фасада.
        /// </summary>
        private static void DecorateSectionOrElevationView(
            Document doc,
            ViewSection view,
            BoundingBoxXYZ buildingBox)
        {
            if (view.CropBox == null) return;

            Transform t = view.CropBox.Transform;
            XYZ rightDir = t.BasisX.Normalize();
            XYZ upDir = t.BasisY.Normalize(); // (0, 0, 1) для вертикальных проекций
            XYZ origin = t.Origin;

            // 1. Проецируем угловые точки габарита здания в систему координат вида (u, v)
            List<XYZ> corners =
            [
                new XYZ(buildingBox.Min.X, buildingBox.Min.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Min.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Max.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Max.Y, buildingBox.Min.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Min.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Min.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Min.X, buildingBox.Max.Y, buildingBox.Max.Z),
                new XYZ(buildingBox.Max.X, buildingBox.Max.Y, buildingBox.Max.Z)
            ];

            double uMin = double.MaxValue;
            double uMax = double.MinValue;
            foreach (XYZ corner in corners)
            {
                double u = (corner - origin).DotProduct(rightDir);
                uMin = Math.Min(uMin, u);
                uMax = Math.Max(uMax, u);
            }

            double zBuildingMin = buildingBox.Min.Z;
            double zBuildingMax = buildingBox.Max.Z;

            int scale = Math.Max(1, view.Scale);
            double scaleFt = scale * MmToFeet;

            // 2. Стили линий и шрифты
            GraphicsStyle? wideStyle = GetOrCreateGostLineStyle(doc, GostGroundSubcategoryName, 0, 0, 0, 4) ?? GetWideLineStyle(doc);
            GraphicsStyle? thinStyle = GetOrCreateGostLineStyle(doc, GostLineSubcategoryName, 0, 0, 0, 1) ?? GetThinLineStyle(doc);

            ElementId fontMarkId = GetOrCreateGostTextType(doc, 2.5, bold: true, "Отметки");
            ElementId fontLayerId = GetOrCreateGostTextType(doc, 2.1, bold: false, "ПирогСлой");
            ElementId fontAxisId = GetOrCreateGostTextType(doc, 3.0, bold: true, "ОсьМарка");
            ElementId fontDimId = GetOrCreateGostTextType(doc, 2.3, bold: false, "ОсьРазмер");

            // 3. Собираем ключевые уровни здания для высотных отметок (с масштабно-зависимой защитой от наложений!)
            List<GostElevationItem> markItems = CollectElevationItems(doc, zBuildingMin, zBuildingMax, scaleFt);
            if (markItems.Count == 0) return;

            // Определяем фактическую отметку земли
            double groundZFt = markItems.FirstOrDefault(m => m.Label.Contains("земл", StringComparison.OrdinalIgnoreCase))?.ElevationFt
                               ?? Math.Min(0.0, zBuildingMin);

            // 4. Вычерчиваем толстую нормативную линию земли с 45° штриховкой грунта
            DrawGostGroundLine(doc, view, origin, rightDir, upDir, uMin, uMax, groundZFt, scaleFt, wideStyle, thinStyle);

            // 5. Вычерчиваем высотные отметки строго в одну строчку вдоль здания
            DrawDualGostElevationMarks(doc, view, origin, rightDir, upDir, uMin, uMax, markItems, scaleFt, fontMarkId, thinStyle);

            // 6. Вычерчиваем используемые координационные оси проекта внизу разреза/фасада с размерной цепочкой
            //    (для разреза — со штрихпунктирными осями через высоту здания по ГОСТ 21.501)
            DrawGostBottomAxesAndDimensions(doc, view, origin, rightDir, upDir, uMin, uMax, groundZFt, zBuildingMax, scaleFt, fontAxisId, fontDimId, thinStyle);

            // 7. Вычерчиваем высотные отметки конька кровли и трубы в верхней части чертежа
            DrawRoofRidgeAndChimneyMarks(doc, view, origin, rightDir, upDir, uMin, uMax, zBuildingMax, scaleFt, fontMarkId, thinStyle);

            // 8. Специфика архитектурных разрезов: вертикальная цепочка высот этажей, внутренние отметки и выноска пирога кровли
            bool isSection = view.ViewType == ViewType.Section;
            if (isSection)
            {
                DrawSectionSpecificInteriorAnnotations(doc, view, origin, rightDir, upDir, uMin, uMax, groundZFt, zBuildingMax, markItems, scaleFt, fontMarkId, fontDimId, fontLayerId, thinStyle);
            }

            // 9. Корректируем границы CropBox вида, чтобы все элементы поместились без обрезки
            AdjustCropBoxToFitGostElements(view, t, origin, uMin, uMax, groundZFt, zBuildingMax, scaleFt, isSection);
        }

        /// <summary>
        /// Вычерчивает нормативную линию земли по ГОСТ 21.501-93 с диагональной штриховкой грунта под 45°.
        /// </summary>
        private static void DrawGostGroundLine(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZFt,
            double scaleFt,
            GraphicsStyle? wideStyle,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double vGround = groundZFt - origin.Z;

                // Выступ линии земли за пределы здания: 25 мм на чертеже
                double groundExtFt = 25.0 * scaleFt;
                double uStart = uMin - groundExtFt;
                double uEnd = uMax + groundExtFt;

                XYZ pStart = origin + (uStart * rightDir) + (vGround * upDir);
                XYZ pEnd = origin + (uEnd * rightDir) + (vGround * upDir);

                if (pStart.DistanceTo(pEnd) < 0.005) return;

                // Толстая линия земли
                Line groundLine = Line.CreateBound(pStart, pEnd);
                DetailCurve curve = doc.Create.NewDetailCurve(view, groundLine);
                TagGostElement(curve, GostGroundComment);
                if (wideStyle != null) try { curve.LineStyle = wideStyle; } catch { }

                // Штриховка грунта под 45° вниз: шаг 3.5 мм, длина засечки 3.5 мм
                double hatchStep = 3.5 * scaleFt;
                double hatchLen = 3.5 * scaleFt;
                double hatchDx = hatchLen * 0.7071; // cos(45°)
                double hatchDy = hatchLen * 0.7071; // sin(45°)

                for (double u = uStart; u <= uEnd; u += hatchStep)
                {
                    XYZ pt1 = origin + (u * rightDir) + (vGround * upDir);
                    XYZ pt2 = origin + ((u - hatchDx) * rightDir) + ((vGround - hatchDy) * upDir);

                    DetailCurve hatchLine = doc.Create.NewDetailCurve(view, Line.CreateBound(pt1, pt2));
                    TagGostElement(hatchLine, GostAnnotationComment);
                    if (thinStyle != null) try { hatchLine.LineStyle = thinStyle; } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает используемые координационные оси внизу разреза/фасада в кружках Ø8 мм
        /// с цепочкой шагов осей и общим габаритным размером между крайними осями по ГОСТ 21.501-93.
        /// </summary>
        private static void DrawGostBottomAxesAndDimensions(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZFt,
            double zBuildingMax,
            double scaleFt,
            ElementId fontAxisId,
            ElementId fontDimId,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double vGround = groundZFt - origin.Z;
                double vRoof = zBuildingMax - origin.Z;
                bool isSection = view.ViewType == ViewType.Section;
                GraphicsStyle? axisStyle = isSection ? (GetOrCreateGostAxisLineStyle(doc) ?? thinStyle) : thinStyle;

                // Положение первой размерной цепочки (шаг осей): 10 мм ниже линии земли
                double vDimStep = vGround - (10.0 * scaleFt);
                // Положение второй размерной линии (общий размер): 16.5 мм ниже линии земли
                double vDimTotal = vGround - (16.5 * scaleFt);
                // Положение центров кружков осей: 25 мм ниже линии земли
                double vBubbles = vGround - (25.0 * scaleFt);
                // Радиус кружка оси: 4.0 мм на чертеже (Ø8 мм по ГОСТ 21.101-97)
                double radius = 4.0 * scaleFt;

                // Получаем только реально существующие используемые оси проекта, пересекающие вид
                List<GostGridItem> grids = GetProjectGridsForView(doc, view, origin, rightDir, uMin, uMax, scaleFt);
                if (grids.Count == 0) return;

                // 1. Для каждой оси вычерчиваем вертикальную линию, кружок Ø8 мм и марку
                foreach (GostGridItem g in grids)
                {
                    double u = g.U;

                    // Для разреза проводим тонкую штрихпунктирную ось через высоту здания по ГОСТ 21.501,
                    // а для фасада — аккуратную выносную под землёй
                    double vAxisTop = isSection ? (vRoof + (5.0 * scaleFt)) : (vGround - (3.5 * scaleFt));
                    XYZ pTop = origin + (u * rightDir) + (vAxisTop * upDir);
                    XYZ pBot = origin + (u * rightDir) + ((vBubbles + radius) * upDir);

                    if (pTop.DistanceTo(pBot) > 0.005)
                    {
                        DetailCurve axisLine = doc.Create.NewDetailCurve(view, Line.CreateBound(pTop, pBot));
                        TagGostElement(axisLine, GostAnnotationComment);
                        if (axisStyle != null) try { axisLine.LineStyle = axisStyle; } catch { }
                    }

                    // Кружок оси Ø8 мм
                    XYZ centerPt = origin + (u * rightDir) + (vBubbles * upDir);
                    DrawCircle(doc, view, centerPt, radius, rightDir, upDir, thinStyle);

                    // Текст марки оси по центру кружка
                    XYZ pText = centerPt + ((1.75 * scaleFt) * upDir);
                    TextNoteOptions axisOpts = new TextNoteOptions
                    {
                        TypeId = fontAxisId,
                        HorizontalAlignment = HorizontalTextAlignment.Center
                    };

                    TextNote axisNote = TextNote.Create(doc, view.Id, pText, g.Name, axisOpts);
                    TagGostElement(axisNote, GostAnnotationComment);
                }

                if (grids.Count < 2) return;

                double uFirst = grids.First().U;
                double uLast = grids.Last().U;
                double tickLen = 2.5 * scaleFt;
                double tickD = tickLen * 0.5 * 0.7071;
                TextNoteOptions dimOpts = new TextNoteOptions
                {
                    TypeId = fontDimId,
                    HorizontalAlignment = HorizontalTextAlignment.Center
                };

                // 2. Линия 1: цепочка шагов между соседними осями
                XYZ pStepStart = origin + (uFirst * rightDir) + (vDimStep * upDir);
                XYZ pStepEnd = origin + (uLast * rightDir) + (vDimStep * upDir);

                if (pStepStart.DistanceTo(pStepEnd) > 0.05)
                {
                    DetailCurve stepCurve = doc.Create.NewDetailCurve(view, Line.CreateBound(pStepStart, pStepEnd));
                    TagGostElement(stepCurve, GostAnnotationComment);
                    if (thinStyle != null) try { stepCurve.LineStyle = thinStyle; } catch { }

                    for (int i = 0; i < grids.Count; i++)
                    {
                        double u = grids[i].U;
                        XYZ t1 = origin + ((u - tickD) * rightDir) + ((vDimStep - tickD) * upDir);
                        XYZ t2 = origin + ((u + tickD) * rightDir) + ((vDimStep + tickD) * upDir);
                        DetailCurve tick = doc.Create.NewDetailCurve(view, Line.CreateBound(t1, t2));
                        TagGostElement(tick, GostAnnotationComment);
                        if (thinStyle != null) try { tick.LineStyle = thinStyle; } catch { }

                        if (i < grids.Count - 1)
                        {
                            double uNext = grids[i + 1].U;
                            int stepMm = (int)Math.Round(((uNext - u) / MmToFeet) / 10.0) * 10;
                            if (stepMm > 0)
                            {
                                string stepText = stepMm.ToString(CultureInfo.InvariantCulture);
                                XYZ pStepText = origin + (((u + uNext) * 0.5) * rightDir) + ((vDimStep + (3.0 * scaleFt)) * upDir);
                                TextNote stepNote = TextNote.Create(doc, view.Id, pStepText, stepText, dimOpts);
                                TagGostElement(stepNote, GostAnnotationComment);
                            }
                        }
                    }
                }

                // 3. Линия 2: общий габаритный размер между крайними осями (если осей > 2)
                if (grids.Count > 2)
                {
                    XYZ pTotStart = origin + (uFirst * rightDir) + (vDimTotal * upDir);
                    XYZ pTotEnd = origin + (uLast * rightDir) + (vDimTotal * upDir);

                    if (pTotStart.DistanceTo(pTotEnd) > 0.05)
                    {
                        DetailCurve totCurve = doc.Create.NewDetailCurve(view, Line.CreateBound(pTotStart, pTotEnd));
                        TagGostElement(totCurve, GostAnnotationComment);
                        if (thinStyle != null) try { totCurve.LineStyle = thinStyle; } catch { }

                        foreach (double uEndPt in new[] { uFirst, uLast })
                        {
                            XYZ t1 = origin + ((uEndPt - tickD) * rightDir) + ((vDimTotal - tickD) * upDir);
                            XYZ t2 = origin + ((uEndPt + tickD) * rightDir) + ((vDimTotal + tickD) * upDir);
                            DetailCurve tick = doc.Create.NewDetailCurve(view, Line.CreateBound(t1, t2));
                            TagGostElement(tick, GostAnnotationComment);
                            if (thinStyle != null) try { tick.LineStyle = thinStyle; } catch { }
                        }

                        int totalDimMm = (int)Math.Round(((uLast - uFirst) / MmToFeet) / 10.0) * 10;
                        string dimText = totalDimMm.ToString(CultureInfo.InvariantCulture);

                        XYZ pDimText = origin + (((uFirst + uLast) * 0.5) * rightDir) + ((vDimTotal + (3.0 * scaleFt)) * upDir);
                        TextNote dimNote = TextNote.Create(doc, view.Id, pDimText, dimText, dimOpts);
                        TagGostElement(dimNote, GostAnnotationComment);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает высотные отметки строго в одну строчку (вертикальную цепочку) вдоль здания:
        /// Слева — полная цепочка высот (земля, чистый пол, подоконники, перемычки, этажи, карниз).
        /// Справа — характерные уровни здания в ровную строчку.
        /// </summary>
        private static void DrawDualGostElevationMarks(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            List<GostElevationItem> markItems,
            double scaleFt,
            ElementId fontMarkId,
            GraphicsStyle? thinStyle)
        {
            double d = 2.2 * scaleFt;          // подъем полочки и полуширина стрелки
            double shelfLen = 14.0 * scaleFt;  // длина полочки
            // Для разрезов оставляем место между зданием и отметками под вертикальные цепочки высот этажей (24 мм)
            double offsetFromWall = (view.ViewType == ViewType.Section ? 24.0 : 16.0) * scaleFt;

            // 1. Отметки СЛЕВА от здания (строго в одну вертикальную строчку)
            double uLeftTip = uMin - offsetFromWall;

            foreach (GostElevationItem item in markItems)
            {
                try
                {
                    double v = item.ElevationFt - origin.Z;
                    XYZ pTip = origin + (uLeftTip * rightDir) + (v * upDir);
                    XYZ pWall = origin + (uMin * rightDir) + (v * upDir);

                    // Выносная линия от стены
                    if (pTip.DistanceTo(pWall) > 0.005)
                    {
                        DetailCurve leader = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWall));
                        TagGostElement(leader, GostAnnotationComment);
                        if (thinStyle != null) try { leader.LineStyle = thinStyle; } catch { }
                    }

                    // Стрелка под 45°
                    XYZ pWingLeft = pTip - (d * rightDir) + (d * upDir);
                    XYZ pWingRight = pTip + (d * rightDir) + (d * upDir);
                    XYZ pShelfEnd = pTip - (shelfLen * rightDir) + (d * upDir);

                    DetailCurve w1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWingLeft));
                    DetailCurve w2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWingRight));
                    DetailCurve shelf = doc.Create.NewDetailCurve(view, Line.CreateBound(pWingRight, pShelfEnd));

                    TagGostElement(w1, GostAnnotationComment);
                    TagGostElement(w2, GostAnnotationComment);
                    TagGostElement(shelf, GostAnnotationComment);

                    if (thinStyle != null)
                    {
                        try { w1.LineStyle = thinStyle; } catch { }
                        try { w2.LineStyle = thinStyle; } catch { }
                        try { shelf.LineStyle = thinStyle; } catch { }
                    }

                    // Числовое значение над полочкой
                    XYZ pText = origin + ((uLeftTip - shelfLen + (0.5 * scaleFt)) * rightDir) + ((v + d + (3.0 * scaleFt)) * upDir);
                    TextNoteOptions noteOpts = new TextNoteOptions
                    {
                        TypeId = fontMarkId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    TextNote elevNote = TextNote.Create(doc, view.Id, pText, item.FormattedMeters, noteOpts);
                    TagGostElement(elevNote, GostAnnotationComment);
                }
                catch { }
            }

            // 2. Отметки СПРАВА от здания (характерные высоты здания строго в одну строчку)
            // На архитектурном разрезе правые внешние высотные отметки исключаются, так как справа
            // на листе размещается таблица «Ведомость составов конструкций», а все высоты здания
            // уже нанесены слева в строчку и внутри разреза по плитам перекрытий!
            if (view.ViewType == ViewType.Section)
            {
                return;
            }

            double uRightTip = uMax + offsetFromWall;
            List<GostElevationItem> rightItems = markItems
                .Where(m => m.Priority >= 70)
                .ToList();

            foreach (GostElevationItem item in rightItems)
            {
                try
                {
                    double v = item.ElevationFt - origin.Z;
                    XYZ pTip = origin + (uRightTip * rightDir) + (v * upDir);
                    XYZ pWall = origin + (uMax * rightDir) + (v * upDir);

                    if (pTip.DistanceTo(pWall) > 0.005)
                    {
                        DetailCurve leader = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWall));
                        TagGostElement(leader, GostAnnotationComment);
                        if (thinStyle != null) try { leader.LineStyle = thinStyle; } catch { }
                    }

                    // Стрелка под 45° и полочка вправо
                    XYZ pWingLeft = pTip - (d * rightDir) + (d * upDir);
                    XYZ pWingRight = pTip + (d * rightDir) + (d * upDir);
                    XYZ pShelfEnd = pTip + (shelfLen * rightDir) + (d * upDir);

                    DetailCurve w1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWingLeft));
                    DetailCurve w2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pTip, pWingRight));
                    DetailCurve shelf = doc.Create.NewDetailCurve(view, Line.CreateBound(pWingLeft, pShelfEnd));

                    TagGostElement(w1, GostAnnotationComment);
                    TagGostElement(w2, GostAnnotationComment);
                    TagGostElement(shelf, GostAnnotationComment);

                    if (thinStyle != null)
                    {
                        try { w1.LineStyle = thinStyle; } catch { }
                        try { w2.LineStyle = thinStyle; } catch { }
                        try { shelf.LineStyle = thinStyle; } catch { }
                    }

                    // Текст над правой полочкой
                    XYZ pText = origin + ((uRightTip + d + (0.8 * scaleFt)) * rightDir) + ((v + d + (3.0 * scaleFt)) * upDir);
                    TextNoteOptions noteOpts = new TextNoteOptions
                    {
                        TypeId = fontMarkId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    TextNote elevNote = TextNote.Create(doc, view.Id, pText, item.FormattedMeters, noteOpts);
                    TagGostElement(elevNote, GostAnnotationComment);
                }
                catch { }
            }
        }

        /// <summary>
        /// Вычерчивает высотные отметки конька кровли и трубы в верхней части чертежа.
        /// </summary>
        private static void DrawRoofRidgeAndChimneyMarks(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double zBuildingMax,
            double scaleFt,
            ElementId fontMarkId,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double d = 2.2 * scaleFt;
                double shelfLen = 12.0 * scaleFt;
                double vRoof = zBuildingMax - origin.Z;

                // 1. Отметка конька кровли по центру
                double uRidge = uMin + ((uMax - uMin) * 0.48);
                XYZ pRidgeTip = origin + (uRidge * rightDir) + (vRoof * upDir);

                // Стрелка направлена вниз к вершине конька
                XYZ rWingLeft = pRidgeTip - (d * rightDir) + (d * upDir);
                XYZ rWingRight = pRidgeTip + (d * rightDir) + (d * upDir);
                XYZ rLeaderTop = pRidgeTip + ((10.0 * scaleFt) * upDir);
                XYZ rShelfEnd = rLeaderTop - (shelfLen * rightDir);

                DetailCurve rw1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pRidgeTip, rWingLeft));
                DetailCurve rw2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pRidgeTip, rWingRight));
                DetailCurve rLeader = doc.Create.NewDetailCurve(view, Line.CreateBound(pRidgeTip, rLeaderTop));
                DetailCurve rShelf = doc.Create.NewDetailCurve(view, Line.CreateBound(rLeaderTop, rShelfEnd));

                TagGostElement(rw1, GostAnnotationComment);
                TagGostElement(rw2, GostAnnotationComment);
                TagGostElement(rLeader, GostAnnotationComment);
                TagGostElement(rShelf, GostAnnotationComment);

                if (thinStyle != null)
                {
                    try { rw1.LineStyle = thinStyle; } catch { }
                    try { rw2.LineStyle = thinStyle; } catch { }
                    try { rLeader.LineStyle = thinStyle; } catch { }
                    try { rShelf.LineStyle = thinStyle; } catch { }
                }

                // Текст отметки конька (например 8,668)
                double ridgeM = zBuildingMax * 0.3048;
                string ridgeText = FormatGostElevation(ridgeM);
                XYZ pRidgeText = origin + ((uRidge - shelfLen) * rightDir) + ((vRoof + (10.0 * scaleFt) + (3.0 * scaleFt)) * upDir);

                TextNoteOptions noteOpts = new TextNoteOptions
                {
                    TypeId = fontMarkId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                };

                TextNote ridgeNote = TextNote.Create(doc, view.Id, pRidgeText, ridgeText, noteOpts);
                TagGostElement(ridgeNote, GostAnnotationComment);

                // 2. Вторая отметка (труба / парапет) справа от конька — только для фасадов, чтобы на разрезе не пересекать флажок кровли
                if (view.ViewType != ViewType.Section && uMax - uMin > 30.0 * MmToFeet * 1000)
                {
                    double uChimney = uMin + ((uMax - uMin) * 0.76);
                    double vChimney = vRoof - (0.8 / 0.3048); // чуть ниже конька
                    XYZ pChimneyTip = origin + (uChimney * rightDir) + (vChimney * upDir);

                    XYZ cWingLeft = pChimneyTip - (d * rightDir) + (d * upDir);
                    XYZ cWingRight = pChimneyTip + (d * rightDir) + (d * upDir);
                    XYZ cLeaderTop = pChimneyTip + ((8.0 * scaleFt) * upDir);
                    XYZ cShelfEnd = cLeaderTop + (shelfLen * rightDir);

                    DetailCurve cw1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pChimneyTip, cWingLeft));
                    DetailCurve cw2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pChimneyTip, cWingRight));
                    DetailCurve cLeader = doc.Create.NewDetailCurve(view, Line.CreateBound(pChimneyTip, cLeaderTop));
                    DetailCurve cShelf = doc.Create.NewDetailCurve(view, Line.CreateBound(cLeaderTop, cShelfEnd));

                    TagGostElement(cw1, GostAnnotationComment);
                    TagGostElement(cw2, GostAnnotationComment);
                    TagGostElement(cLeader, GostAnnotationComment);
                    TagGostElement(cShelf, GostAnnotationComment);

                    if (thinStyle != null)
                    {
                        try { cw1.LineStyle = thinStyle; } catch { }
                        try { cw2.LineStyle = thinStyle; } catch { }
                        try { cLeader.LineStyle = thinStyle; } catch { }
                        try { cShelf.LineStyle = thinStyle; } catch { }
                    }

                    string chimneyText = FormatGostElevation((zBuildingMax - (0.8 / 0.3048)) * 0.3048);
                    XYZ pChimneyText = origin + ((uChimney + (2.0 * scaleFt)) * rightDir) + ((vChimney + (8.0 * scaleFt) + (3.0 * scaleFt)) * upDir);
                    TextNote chimneyNote = TextNote.Create(doc, view.Id, pChimneyText, chimneyText, noteOpts);
                    TagGostElement(chimneyNote, GostAnnotationComment);
                }
            }
            catch { }
        }

        /// <summary>
        /// Специфика архитектурных разрезов по ГОСТ 21.501:
        /// 1. Вертикальная размерная цепочка высот этажей + общая высота здания слева;
        /// 2. Внутренние отметки уровней чистых полов на перекрытиях (±0,000, +3,300...);
        /// 3. Выноска-«этажерка» состава кровли (реальные слои из модели или норматив СП 17.13330).
        /// </summary>
        private static void DrawSectionSpecificInteriorAnnotations(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double uMax,
            double groundZFt,
            double zBuildingMax,
            List<GostElevationItem> markItems,
            double scaleFt,
            ElementId fontMarkId,
            ElementId fontDimId,
            ElementId fontLayerId,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double d = 2.0 * scaleFt;
                double shelfLen = 10.0 * scaleFt;

                // Отбираем только реальные уровни этажей / перекрытий (без подоконников, перемычек, земли и конька!)
                List<GostElevationItem> floorLevelItems = markItems
                    .Where(m => m.Priority >= 80 &&
                                !m.Label.Contains("земл", StringComparison.OrdinalIgnoreCase) &&
                                !m.Label.Contains("конек", StringComparison.OrdinalIgnoreCase) &&
                                !m.Label.Contains("конёк", StringComparison.OrdinalIgnoreCase) &&
                                Math.Abs(m.ElevationFt - zBuildingMax) >= 1.0)
                    .OrderBy(m => m.ElevationFt)
                    .ToList();

                // 1. Вертикальная размерная цепочка высот этажей + общая высота здания слева по ГОСТ 21.501
                DrawSectionVerticalHeightChain(
                    doc, view, origin, rightDir, upDir, uMin, zBuildingMax,
                    floorLevelItems, scaleFt, fontDimId, thinStyle);

                // 2. Внутренние высотные отметки строго на плитах перекрытий (±0,000, +3,300, +6,600...)
                double uInteriorMark = uMin + ((uMax - uMin) * 0.42);
                double lastPlacedV = double.MinValue;
                double minVertGap = 6.5 * scaleFt;

                foreach (GostElevationItem item in floorLevelItems)
                {
                    double v = item.ElevationFt - origin.Z;
                    if (v - lastPlacedV < minVertGap) continue;
                    lastPlacedV = v;

                    XYZ pSlabTip = origin + (uInteriorMark * rightDir) + (v * upDir);

                    // Стрелка опирается острием прямо на чистый пол / перекрытие
                    XYZ w1 = pSlabTip - (d * rightDir) + (d * upDir);
                    XYZ w2 = pSlabTip + (d * rightDir) + (d * upDir);
                    XYZ stemTop = pSlabTip + ((2.2 * scaleFt) * upDir);
                    XYZ shelfEnd = stemTop + (shelfLen * rightDir);

                    DetailCurve cw1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pSlabTip, w1));
                    DetailCurve cw2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pSlabTip, w2));
                    DetailCurve stem = doc.Create.NewDetailCurve(view, Line.CreateBound(pSlabTip, stemTop));
                    DetailCurve shelf = doc.Create.NewDetailCurve(view, Line.CreateBound(stemTop, shelfEnd));

                    TagGostElement(cw1, GostAnnotationComment);
                    TagGostElement(cw2, GostAnnotationComment);
                    TagGostElement(stem, GostAnnotationComment);
                    TagGostElement(shelf, GostAnnotationComment);

                    if (thinStyle != null)
                    {
                        try { cw1.LineStyle = thinStyle; } catch { }
                        try { cw2.LineStyle = thinStyle; } catch { }
                        try { stem.LineStyle = thinStyle; } catch { }
                        try { shelf.LineStyle = thinStyle; } catch { }
                    }

                    string textVal = Math.Abs(item.ElevationFt * 0.3048) < 0.05 ? "±0,000" : item.FormattedMeters;
                    XYZ pText = origin + ((uInteriorMark + (1.5 * scaleFt)) * rightDir) + ((v + (2.2 * scaleFt) + (2.8 * scaleFt)) * upDir);

                    TextNoteOptions noteOpts = new TextNoteOptions
                    {
                        TypeId = fontMarkId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    TextNote note = TextNote.Create(doc, view.Id, pText, textVal, noteOpts);
                    TagGostElement(note, GostAnnotationComment);
                }

                // 3. Выносная «этажерка» пирога кровли (читаем реальные слои модели или норматив СП 17.13330)
                double uRoofFlag = uMin + ((uMax - uMin) * 0.58);
                double vRoofFlag = (zBuildingMax - origin.Z) + (3.0 * scaleFt);
                XYZ roofLeaderStart = origin + (uRoofFlag * rightDir) + ((zBuildingMax - origin.Z) * upDir);

                SectionSheetBuilder.ConstructionCallout? roofCallout =
                    SectionSheetBuilder.ExtractModelConstructionCallouts(doc).FirstOrDefault();

                string roofHeader = roofCallout != null
                    ? $"{roofCallout.Title} ({roofCallout.Code})"
                    : "Кровля (Кр-1)";

                (string Name, string Thickness)[] roofLayers = roofCallout != null && roofCallout.Layers.Count > 0
                    ? roofCallout.Layers.Select(l => (l.Name, $"– {l.ThicknessMm:0} мм")).ToArray()
                    : [
                        ("Балласт — гравий мытый фр. 20–40 мм", "– 50 мм"),
                        ("Фильтрующий слой (геотекстиль)", "– 2 мм"),
                        ("Профилированная дренажная мембрана", "– 8 мм"),
                        ("Экструзионный пенополистирол (XPS)", "– 150 мм"),
                        ("Защитный слой (геотекстиль 300 г/м²)", "– 2 мм"),
                        ("Гидроизоляционная мембрана (2 слоя)", "– 8 мм"),
                        ("Цементно-песчаная стяжка с праймером", "– 40 мм"),
                        ("Керамзитобетон (уклонообразующий слой)", "– 80 мм"),
                        ("Железобетонная плита покрытия", "– 200 мм")
                    ];

                DrawGostFlagCallout(doc, view, origin, rightDir, upDir,
                    uLeft: uRoofFlag, vBottom: vRoofFlag,
                    leaderStartPoint: roofLeaderStart,
                    layers: roofLayers,
                    scaleFt: scaleFt,
                    fontLayerId: fontLayerId,
                    thinStyle: thinStyle,
                    arrowPointingUp: false,
                    headerTitle: roofHeader,
                    fontHeaderId: fontMarkId);
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает вертикальные размерные цепочки высот этажей и общей высоты здания слева на разрезе (ГОСТ 21.501 / 2.307).
        /// </summary>
        private static void DrawSectionVerticalHeightChain(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uMin,
            double zBuildingMax,
            List<GostElevationItem> floorLevels,
            double scaleFt,
            ElementId fontDimId,
            GraphicsStyle? thinStyle)
        {
            try
            {
                // Собираем уникальные отметки по возрастанию: уровни этажей + верх здания
                List<double> elevs = floorLevels.Select(f => f.ElevationFt).OrderBy(z => z).ToList();
                if (elevs.Count == 0 || (zBuildingMax - elevs[^1]) > (500.0 * MmToFeet))
                {
                    elevs.Add(zBuildingMax);
                }

                // Фильтруем слишком близкие отметки (не менее 6.2 мм на листе и не менее 600 мм в модели)
                double minDimStepFt = Math.Max(600.0 * MmToFeet, 6.2 * scaleFt);
                List<double> cleanElevs = [];
                foreach (double z in elevs)
                {
                    if (cleanElevs.Count == 0 || (z - cleanElevs[^1]) >= minDimStepFt)
                    {
                        cleanElevs.Add(z);
                    }
                }
                if (cleanElevs.Count < 2) return;

                double uStepLine = uMin - (7.5 * scaleFt);
                double uTotalLine = uMin - (14.5 * scaleFt);
                double extOut = 2.0 * scaleFt;
                double tickD = 1.25 * scaleFt * 0.7071;

                double vFirst = cleanElevs.First() - origin.Z;
                double vLast = cleanElevs.Last() - origin.Z;
                XYZ viewDir = view.ViewDirection.Normalize();

                TextNoteOptions dimOpts = new TextNoteOptions
                {
                    TypeId = fontDimId,
                    HorizontalAlignment = HorizontalTextAlignment.Center
                };

                void DrawRotatedDimText(double uPos, double vPos, string text)
                {
                    try
                    {
                        XYZ pt = origin + (uPos * rightDir) + (vPos * upDir);
                        TextNote tn = TextNote.Create(doc, view.Id, pt, text, dimOpts);
                        TagGostElement(tn, GostAnnotationComment);
                        Line axis = Line.CreateUnbound(pt, viewDir);
                        ElementTransformUtils.RotateElement(doc, tn.Id, axis, Math.PI * 0.5);
                    }
                    catch { }
                }

                // 1. Вертикальная линия поэтажных высот
                DetailCurve stepAxis = doc.Create.NewDetailCurve(view, Line.CreateBound(
                    origin + (uStepLine * rightDir) + ((vFirst - extOut) * upDir),
                    origin + (uStepLine * rightDir) + ((vLast + extOut) * upDir)));
                TagGostElement(stepAxis, GostAnnotationComment);
                if (thinStyle != null) try { stepAxis.LineStyle = thinStyle; } catch { }

                for (int i = 0; i < cleanElevs.Count; i++)
                {
                    double v = cleanElevs[i] - origin.Z;

                    // Короткая выносная от стены до размерной линии
                    DetailCurve witness = doc.Create.NewDetailCurve(view, Line.CreateBound(
                        origin + ((uMin - (1.5 * scaleFt)) * rightDir) + (v * upDir),
                        origin + ((uStepLine - extOut) * rightDir) + (v * upDir)));
                    TagGostElement(witness, GostAnnotationComment);
                    if (thinStyle != null) try { witness.LineStyle = thinStyle; } catch { }

                    // Засечка 45°
                    DetailCurve tick = doc.Create.NewDetailCurve(view, Line.CreateBound(
                        origin + ((uStepLine - tickD) * rightDir) + ((v - tickD) * upDir),
                        origin + ((uStepLine + tickD) * rightDir) + ((v + tickD) * upDir)));
                    TagGostElement(tick, GostAnnotationComment);
                    if (thinStyle != null) try { tick.LineStyle = thinStyle; } catch { }

                    if (i < cleanElevs.Count - 1)
                    {
                        double vNext = cleanElevs[i + 1] - origin.Z;
                        int stepMm = (int)Math.Round(((cleanElevs[i + 1] - cleanElevs[i]) / MmToFeet) / 10.0) * 10;
                        if (stepMm > 0)
                        {
                            DrawRotatedDimText(uStepLine - (2.6 * scaleFt), (v + vNext) * 0.5, stepMm.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                }

                // 2. Вторая линия: общий габарит высоты здания (если этажей >= 2)
                if (cleanElevs.Count > 2)
                {
                    DetailCurve totAxis = doc.Create.NewDetailCurve(view, Line.CreateBound(
                        origin + (uTotalLine * rightDir) + ((vFirst - extOut) * upDir),
                        origin + (uTotalLine * rightDir) + ((vLast + extOut) * upDir)));
                    TagGostElement(totAxis, GostAnnotationComment);
                    if (thinStyle != null) try { totAxis.LineStyle = thinStyle; } catch { }

                    foreach (double vEnd in new[] { vFirst, vLast })
                    {
                        DetailCurve wTot = doc.Create.NewDetailCurve(view, Line.CreateBound(
                            origin + ((uStepLine - extOut) * rightDir) + (vEnd * upDir),
                            origin + ((uTotalLine - extOut) * rightDir) + (vEnd * upDir)));
                        TagGostElement(wTot, GostAnnotationComment);
                        if (thinStyle != null) try { wTot.LineStyle = thinStyle; } catch { }

                        DetailCurve tick = doc.Create.NewDetailCurve(view, Line.CreateBound(
                            origin + ((uTotalLine - tickD) * rightDir) + ((vEnd - tickD) * upDir),
                            origin + ((uTotalLine + tickD) * rightDir) + ((vEnd + tickD) * upDir)));
                        TagGostElement(tick, GostAnnotationComment);
                        if (thinStyle != null) try { tick.LineStyle = thinStyle; } catch { }
                    }

                    int totMm = (int)Math.Round(((cleanElevs.Last() - cleanElevs.First()) / MmToFeet) / 10.0) * 10;
                    if (totMm > 0)
                    {
                        DrawRotatedDimText(uTotalLine - (2.6 * scaleFt), (vFirst + vLast) * 0.5, totMm.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает нормативную ГОСТ-выноску пирога конструкции («флажок» / табличка слоев) с выноской и стрелкой к конструкции.
        /// Каждая строка содержит наименование слоя слева и толщину со знаком минус справа, подчеркнутые горизонтальной линией.
        /// </summary>
        private static void DrawGostFlagCallout(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uLeft,
            double vBottom,
            XYZ leaderStartPoint,
            (string Name, string Thickness)[] layers,
            double scaleFt,
            ElementId fontLayerId,
            GraphicsStyle? thinStyle,
            bool arrowPointingUp,
            string? headerTitle = null,
            ElementId? fontHeaderId = null)
        {
            try
            {
                if (layers == null || layers.Length == 0) return;

                double totalWidthMm = 86.0; // 86 мм ширина флажка для свободного размещения наименований и толщин
                double rowHeightMm = 4.4;   // 4.4 мм высота строки
                double totalWidthFt = totalWidthMm * scaleFt;
                double rowHeightFt = rowHeightMm * scaleFt;

                int rowCount = layers.Length;
                double totalHeightFt = rowCount * rowHeightFt;

                double vStart = vBottom + totalHeightFt;

                // Вертикальная стойка флажка (линия слева)
                // Если стрелка направлена вверх (для пола): вертикальная стойка продолжается вверх на 3.5 мм над верхней полочкой
                // и оканчивается острой стрелкой вверх, указывающей на конструкцию/вверх
                // Если стрелка вниз (для кровли): вертикальная стойка опускается к конструкции leaderStartPoint
                double arrowExtMm = 3.8;
                double arrowExtFt = arrowExtMm * scaleFt;

                XYZ pColTop = origin + (uLeft * rightDir) + ((vStart + (arrowPointingUp ? arrowExtFt : 0.0)) * upDir);
                XYZ pColBot = origin + (uLeft * rightDir) + (vBottom * upDir);

                // Отрисовка стрелки на вертикальной линии:
                if (arrowPointingUp)
                {
                    // Вертикальная линия со стрелкой вверх на верхнем конце
                    DetailCurve colLine = doc.Create.NewDetailCurve(view, Line.CreateBound(pColBot, pColTop));
                    TagGostElement(colLine, GostAnnotationComment);
                    if (thinStyle != null) try { colLine.LineStyle = thinStyle; } catch { }

                    // Стрелка вверх на pColTop
                    double aLen = 2.0 * scaleFt;
                    double aWidth = 0.55 * scaleFt;
                    XYZ aLeft = pColTop - (aLen * upDir) - (aWidth * rightDir);
                    XYZ aRight = pColTop - (aLen * upDir) + (aWidth * rightDir);
                    DetailCurve arrow1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pColTop, aLeft));
                    DetailCurve arrow2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pColTop, aRight));
                    TagGostElement(arrow1, GostAnnotationComment);
                    TagGostElement(arrow2, GostAnnotationComment);
                    if (thinStyle != null)
                    {
                        try { arrow1.LineStyle = thinStyle; } catch { }
                        try { arrow2.LineStyle = thinStyle; } catch { }
                    }
                }
                else
                {
                    // Кровля: вертикальная линия от верхней полочки вниз до leaderStartPoint
                    XYZ pRoofLeaderEnd = leaderStartPoint;
                    DetailCurve colLine = doc.Create.NewDetailCurve(view, Line.CreateBound(pRoofLeaderEnd, pColTop));
                    TagGostElement(colLine, GostAnnotationComment);
                    if (thinStyle != null) try { colLine.LineStyle = thinStyle; } catch { }

                    // Стрелка вниз на leaderStartPoint
                    double aLen = 2.0 * scaleFt;
                    double aWidth = 0.55 * scaleFt;
                    XYZ aLeft = pRoofLeaderEnd + (aLen * upDir) - (aWidth * rightDir);
                    XYZ aRight = pRoofLeaderEnd + (aLen * upDir) + (aWidth * rightDir);
                    DetailCurve arrow1 = doc.Create.NewDetailCurve(view, Line.CreateBound(pRoofLeaderEnd, aLeft));
                    DetailCurve arrow2 = doc.Create.NewDetailCurve(view, Line.CreateBound(pRoofLeaderEnd, aRight));
                    TagGostElement(arrow1, GostAnnotationComment);
                    TagGostElement(arrow2, GostAnnotationComment);
                    if (thinStyle != null)
                    {
                        try { arrow1.LineStyle = thinStyle; } catch { }
                        try { arrow2.LineStyle = thinStyle; } catch { }
                    }
                }

                double curV = vStart;

                // Верхняя горизонтальная полочка флажка
                XYZ pTopL = origin + (uLeft * rightDir) + (curV * upDir);
                XYZ pTopR = origin + ((uLeft + totalWidthFt) * rightDir) + (curV * upDir);
                DetailCurve topLine = doc.Create.NewDetailCurve(view, Line.CreateBound(pTopL, pTopR));
                TagGostElement(topLine, GostAnnotationComment);
                if (thinStyle != null) try { topLine.LineStyle = thinStyle; } catch { }

                if (!string.IsNullOrWhiteSpace(headerTitle))
                {
                    ElementId hdrType = (fontHeaderId != null && fontHeaderId != ElementId.InvalidElementId) ? fontHeaderId : fontLayerId;
                    TextNoteOptions hdrOpts = new TextNoteOptions
                    {
                        TypeId = hdrType,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };
                    XYZ pHdr = origin + ((uLeft + (1.2 * scaleFt)) * rightDir) + ((curV + (3.6 * scaleFt)) * upDir);
                    TextNote hdrNote = TextNote.Create(doc, view.Id, pHdr, headerTitle, hdrOpts);
                    TagGostElement(hdrNote, GostAnnotationComment);
                }

                TextNoteOptions leftOpts = new TextNoteOptions
                {
                    TypeId = fontLayerId,
                    HorizontalAlignment = HorizontalTextAlignment.Left
                };

                for (int i = 0; i < rowCount; i++)
                {
                    double nextV = curV - rowHeightFt;

                    // Горизонтальная линия под строкой
                    XYZ pShelfL = origin + (uLeft * rightDir) + (nextV * upDir);
                    XYZ pShelfR = origin + ((uLeft + totalWidthFt) * rightDir) + (nextV * upDir);
                    DetailCurve shelf = doc.Create.NewDetailCurve(view, Line.CreateBound(pShelfL, pShelfR));
                    TagGostElement(shelf, GostAnnotationComment);
                    if (thinStyle != null) try { shelf.LineStyle = thinStyle; } catch { }

                    // Текст наименования слоя (слева)
                    XYZ pTextL = origin + ((uLeft + (1.2 * scaleFt)) * rightDir) + ((nextV + (3.4 * scaleFt)) * upDir);
                    TextNote nameNote = TextNote.Create(doc, view.Id, pTextL, layers[i].Name, leftOpts);
                    TagGostElement(nameNote, GostAnnotationComment);

                    // Текст толщины слоя со знаком минус (выравнивание слева от фиксированной позиции 66 мм)
                    XYZ pTextR = origin + ((uLeft + (66.0 * scaleFt)) * rightDir) + ((nextV + (3.4 * scaleFt)) * upDir);
                    TextNote thkNote = TextNote.Create(doc, view.Id, pTextR, layers[i].Thickness, leftOpts);
                    TagGostElement(thkNote, GostAnnotationComment);

                    curV = nextV;
                }
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает классическую «этажерку» пирога конструкции по ГОСТ 21.501-93 Форма 4.
        /// </summary>
        private static void DrawMultilayerCalloutStack(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            XYZ upDir,
            double uLeft,
            double vTop,
            XYZ leaderStartPoint,
            string[] layers,
            string? totalThkText,
            double scaleFt,
            ElementId fontLayerId,
            GraphicsStyle? thinStyle)
        {
            try
            {
                double shelfWidth = 52.0 * scaleFt;
                double rowHeight = 2.9 * scaleFt;

                // Линия-выноска от конструкции к этажерке
                XYZ calloutBasePt = origin + (uLeft * rightDir) + (vTop * upDir);
                if (leaderStartPoint.DistanceTo(calloutBasePt) > 0.005)
                {
                    DetailCurve leaderLine = doc.Create.NewDetailCurve(view, Line.CreateBound(leaderStartPoint, calloutBasePt));
                    TagGostElement(leaderLine, GostAnnotationComment);
                    if (thinStyle != null) try { leaderLine.LineStyle = thinStyle; } catch { }
                }

                double curV = vTop;

                // Полочки и текстовые строки слоев
                for (int i = 0; i < layers.Length; i++)
                {
                    XYZ pShelfStart = origin + (uLeft * rightDir) + (curV * upDir);
                    XYZ pShelfEnd = origin + ((uLeft + shelfWidth) * rightDir) + (curV * upDir);

                    DetailCurve shelf = doc.Create.NewDetailCurve(view, Line.CreateBound(pShelfStart, pShelfEnd));
                    TagGostElement(shelf, GostAnnotationComment);
                    if (thinStyle != null) try { shelf.LineStyle = thinStyle; } catch { }

                    // Текст слоя над полочкой
                    XYZ pText = origin + ((uLeft + (1.2 * scaleFt)) * rightDir) + ((curV + (2.2 * scaleFt)) * upDir);
                    TextNoteOptions noteOpts = new TextNoteOptions
                    {
                        TypeId = fontLayerId,
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    TextNote layerNote = TextNote.Create(doc, view.Id, pText, layers[i], noteOpts);
                    TagGostElement(layerNote, GostAnnotationComment);

                    curV -= rowHeight;
                }

                // Замыкающая нижняя полочка
                XYZ pBotStart = origin + (uLeft * rightDir) + (curV * upDir);
                XYZ pBotEnd = origin + ((uLeft + shelfWidth) * rightDir) + (curV * upDir);
                DetailCurve botShelf = doc.Create.NewDetailCurve(view, Line.CreateBound(pBotStart, pBotEnd));
                TagGostElement(botShelf, GostAnnotationComment);
                if (thinStyle != null) try { botShelf.LineStyle = thinStyle; } catch { }

                // Вертикальная засечка толщины слева (если задана)
                if (!string.IsNullOrWhiteSpace(totalThkText))
                {
                    XYZ pBracketTop = origin + ((uLeft - (3.5 * scaleFt)) * rightDir) + (vTop * upDir);
                    XYZ pBracketBot = origin + ((uLeft - (3.5 * scaleFt)) * rightDir) + (curV * upDir);
                    DetailCurve bracket = doc.Create.NewDetailCurve(view, Line.CreateBound(pBracketTop, pBracketBot));
                    TagGostElement(bracket, GostAnnotationComment);
                    if (thinStyle != null) try { bracket.LineStyle = thinStyle; } catch { }

                    XYZ pThkText = origin + ((uLeft - (5.0 * scaleFt)) * rightDir) + (((vTop + curV) / 2.0 + (1.0 * scaleFt)) * upDir);
                    TextNoteOptions thkOpts = new TextNoteOptions
                    {
                        TypeId = fontLayerId,
                        HorizontalAlignment = HorizontalTextAlignment.Right
                    };
                    TextNote thkNote = TextNote.Create(doc, view.Id, pThkText, totalThkText, thkOpts);
                    TagGostElement(thkNote, GostAnnotationComment);
                }
            }
            catch { }
        }

        /// <summary>
        /// Вычерчивает замкнутый кружок через два полукруга в Revit API.
        /// </summary>
        private static void DrawCircle(
            Document doc,
            View view,
            XYZ centerPt,
            double radius,
            XYZ xAxis,
            XYZ yAxis,
            GraphicsStyle? style)
        {
            try
            {
                Arc arc1 = Arc.Create(centerPt, radius, 0.0, Math.PI, xAxis, yAxis);
                Arc arc2 = Arc.Create(centerPt, radius, Math.PI, 2.0 * Math.PI, xAxis, yAxis);

                DetailCurve c1 = doc.Create.NewDetailCurve(view, arc1);
                DetailCurve c2 = doc.Create.NewDetailCurve(view, arc2);

                TagGostElement(c1, GostAnnotationComment);
                TagGostElement(c2, GostAnnotationComment);

                if (style != null)
                {
                    try { c1.LineStyle = style; } catch { }
                    try { c2.LineStyle = style; } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Проецирует только реально существующие и используемые координационные оси здания на плоскость проекции вида.
        /// Не создает искусственных осей, если их нет в модели.
        /// </summary>
        private static List<GostGridItem> GetProjectGridsForView(
            Document doc,
            ViewSection view,
            XYZ origin,
            XYZ rightDir,
            double uMin,
            double uMax,
            double scaleFt)
        {
            return GostGridManager.GetUsedGridsForSectionOrElevation(doc, view, origin, rightDir, uMin, uMax, scaleFt);
        }

        /// <summary>
        /// Подгоняет CropBox вида так, чтобы здание, земля, строчка отметок и нижние кружки осей с размерами идеально поместились.
        /// </summary>
        private static void AdjustCropBoxToFitGostElements(
            ViewSection view,
            Transform t,
            XYZ origin,
            double uMin,
            double uMax,
            double groundZFt,
            double roofZFt,
            double scaleFt,
            bool isSection)
        {
            try
            {
                double vGround = groundZFt - origin.Z;
                double vRoof = roofZFt - origin.Z;

                // Запас слева: для разрезов учитываем 2 вертикальные цепочки размеров + колонку отметок (56 мм), для фасадов — 45 мм
                double leftPadFt = (isSection ? 56.0 : 45.0) * scaleFt;
                // Запас справа: для разрезов учитываем правый край флажка кровли (uRoofFlag + 88 мм), для фасадов — отметки 45 мм
                double flagRightOverflowFt = (uMin + ((uMax - uMin) * 0.58) + (90.0 * scaleFt)) - uMax;
                double rightPadFt = isSection ? Math.Max(14.0 * scaleFt, flagRightOverflowFt) : (45.0 * scaleFt);
                // Запас снизу (под линию земли, две размерные линии и кружки осей Ø8 мм на отметке -32 мм: 45 мм)
                double bottomPadFt = 45.0 * scaleFt;
                // Запас сверху (под отметку конька и этажерку кровли: 58 мм для разреза, 35 мм для фасада)
                double topPadFt = (isSection ? 58.0 : 35.0) * scaleFt;

                BoundingBoxXYZ curCb = view.CropBox;
                double minZ;
                double maxZ;
                if (isSection)
                {
                    double farOff = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR)?.AsDouble() ?? (15000.0 * MmToFeet);
                    if (farOff < 1500.0 * MmToFeet) farOff = 15000.0 * MmToFeet;
                    maxZ = curCb.Max.Z > (50000.0 * MmToFeet) ? 0.0 : curCb.Max.Z;
                    minZ = curCb.Min.Z < (maxZ - (500.0 * MmToFeet))
                        ? Math.Min(curCb.Min.Z, maxZ - (1500.0 * MmToFeet))
                        : (maxZ - farOff);
                }
                else
                {
                    minZ = Math.Min(curCb.Min.Z, -1000.0 * MmToFeet);
                    maxZ = Math.Max(curCb.Max.Z, 500000.0 * MmToFeet);
                }

                BoundingBoxXYZ cropBox = new BoundingBoxXYZ
                {
                    Transform = t,
                    Min = new XYZ(uMin - leftPadFt, vGround - bottomPadFt, minZ),
                    Max = new XYZ(uMax + rightPadFt, vRoof + topPadFt, maxZ)
                };

                view.CropBox = cropBox;
                view.CropBoxActive = true;
                view.CropBoxVisible = false;
            }
            catch { }
        }

        /// <summary>
        /// Собирает список характерных высотных отметок здания по ГОСТ (без учета генплана).
        /// </summary>
        private static List<GostElevationItem> CollectElevationItems(Document doc, double zMin, double zMax, double scaleFt)
        {
            List<GostElevationItem> rawItems = [];

            // 1. Уровни проекта (Levels), исключая любые уровни генплана
            List<Level> levels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .Where(lvl =>
                {
                    string name = lvl.Name ?? string.Empty;
                    return !name.StartsWith("ГП", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("Генплан", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("Site", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("Топо", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("Земл", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(l => l.Elevation)
                .ToList();

            bool hasZeroLevel = false;
            foreach (Level lvl in levels)
            {
                double elevFt = lvl.Elevation;
                double elevM = elevFt * 0.3048;

                // Пропускаем уровни глубже -1.0 м (подземный котлован/фундамент), если это не чистый пол
                if (elevM < -1.0) continue;

                string label;
                int priority;

                if (Math.Abs(elevM) < 0.05)
                {
                    label = "Ур. ч. п.";
                    priority = 100;
                    hasZeroLevel = true;
                }
                else
                {
                    label = lvl.Name;
                    priority = 80;
                }

                rawItems.Add(new GostElevationItem(elevFt, FormatGostElevation(elevM), label, priority));
            }

            // Чистый пол 0.000 обязателен для архитектурного чертежа
            if (!hasZeroLevel)
            {
                rawItems.Add(new GostElevationItem(0.0, "0,000", "Ур. ч. п.", 100));
            }

            // 2. Отметка планировочной земли (отмостки здания)
            // По ГОСТ отмостка/уровень земли у входа обычно на -0.150 м (или от -0.100 до -0.300 м)
            // ИСКЛЮЧАЕМ любые отметки генплана (-1.6м, -3.2м и т.д.)
            double groundM = -0.150;
            try
            {
                var exteriorWalls = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Walls)
                    .WhereElementIsNotElementType()
                    .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w))
                    .ToList();

                double minWallZ = double.MaxValue;
                foreach (var w in exteriorWalls)
                {
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z * 0.3048 >= -0.60 && bb.Min.Z * 0.3048 <= -0.05)
                    {
                        minWallZ = Math.Min(minWallZ, bb.Min.Z);
                    }
                }

                if (minWallZ < double.MaxValue)
                {
                    groundM = Math.Round(minWallZ * 0.3048, 2);
                }
            }
            catch { }

            double groundFt = groundM / 0.3048;
            rawItems.Add(new GostElevationItem(groundFt, FormatGostElevation(groundM), "Ур. земли", 95));

            // 3. Архитектурные отметки окон и дверей (низ и верх проемов)
            try
            {
                var openings = new FilteredElementCollector(doc)
                    .WherePasses(new LogicalOrFilter(
                        new ElementCategoryFilter(BuiltInCategory.OST_Windows),
                        new ElementCategoryFilter(BuiltInCategory.OST_Doors)))
                    .WhereElementIsNotElementType()
                    .Where(e => !SheetLayoutEngine.IsSitePlanElement(doc, e))
                    .ToList();

                List<double> sillHeightsM = [];
                List<double> headHeightsM = [];

                foreach (Element op in openings)
                {
                    BoundingBoxXYZ? bb = op.get_BoundingBox(null);
                    if (bb == null) continue;

                    double sillM = Math.Round(bb.Min.Z * 0.3048, 2);
                    double headM = Math.Round(bb.Max.Z * 0.3048, 2);

                    if (sillM > 0.30 && sillM < (zMax * 0.3048 - 1.0))
                    {
                        sillHeightsM.Add(sillM);
                    }
                    if (headM > 1.80 && headM < (zMax * 0.3048 - 0.5))
                    {
                        headHeightsM.Add(headM);
                    }
                }

                var topSills = sillHeightsM
                    .GroupBy(h => Math.Round(h, 1))
                    .OrderByDescending(g => g.Count())
                    .Take(3)
                    .Select(g => g.Key);

                foreach (double sM in topSills)
                {
                    rawItems.Add(new GostElevationItem(sM / 0.3048, FormatGostElevation(sM), "Низ проема", 65));
                }

                var topHeads = headHeightsM
                    .GroupBy(h => Math.Round(h, 1))
                    .OrderByDescending(g => g.Count())
                    .Take(2)
                    .Select(g => g.Key);

                foreach (double hM in topHeads)
                {
                    rawItems.Add(new GostElevationItem(hM / 0.3048, FormatGostElevation(hM), "Верх проема", 65));
                }
            }
            catch { }

            // 4. Отметка карниза (верх наружных стен здания)
            try
            {
                var walls = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Walls)
                    .WhereElementIsNotElementType()
                    .Where(w => !SheetLayoutEngine.IsSitePlanElement(doc, w))
                    .ToList();

                double maxWallZ = double.MinValue;
                foreach (var w in walls)
                {
                    BoundingBoxXYZ? bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Max.Z > maxWallZ)
                    {
                        maxWallZ = bb.Max.Z;
                    }
                }

                if (maxWallZ > 0)
                {
                    double corniceM = Math.Round(maxWallZ * 0.3048, 3);
                    rawItems.Add(new GostElevationItem(maxWallZ, FormatGostElevation(corniceM), "Низ карниза", 75));
                }
            }
            catch { }

            // 5. Отметка парапета / конька кровли (по чистому габариту здания)
            double roofM = Math.Round(zMax * 0.3048, 3);
            rawItems.Add(new GostElevationItem(zMax, FormatGostElevation(roofM), "Конек", 85));

            // 6. Фильтрация слишком близких отметок (не менее 6.2 мм на листе, чтобы подписи никогда не налезали друг на друга!)
            double minDistFt = Math.Max(350.0 * MmToFeet, 6.2 * scaleFt);
            return FilterOverlappingElevations(rawItems, minDistFt);
        }

        /// <summary>
        /// Устраняет наложение близких отметок (оставляет более приоритетные).
        /// </summary>
        private static List<GostElevationItem> FilterOverlappingElevations(List<GostElevationItem> items, double minDistanceFt)
        {
            var sorted = items.OrderBy(i => i.ElevationFt).ToList();
            List<GostElevationItem> filtered = [];

            foreach (GostElevationItem item in sorted)
            {
                if (filtered.Count == 0)
                {
                    filtered.Add(item);
                    continue;
                }

                GostElevationItem last = filtered[^1];
                if (Math.Abs(item.ElevationFt - last.ElevationFt) < minDistanceFt)
                {
                    if (item.Priority > last.Priority)
                    {
                        filtered[^1] = item;
                    }
                }
                else
                {
                    filtered.Add(item);
                }
            }

            return filtered;
        }

        /// <summary>
        /// Надежно и полностью удаляет ранее построенные плагином выноски пирогов, высотные отметки, оси и линию земли.
        /// Очищает как элементы с ExtensibleStorage / спец-стилями линий, так и старые текстовые надписи и кривые.
        /// </summary>
        public static void CleanPreviousGostAnnotations(Document doc, View view)
        {
            try
            {
                List<ElementId> toDelete = [];
                Schema? schema = null;
                try { schema = Schema.Lookup(GostStorageGuid); } catch { }

                // 1. Поиск и удаление TextNote
                var notes = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(TextNote))
                    .Cast<TextNote>()
                    .ToList();

                foreach (TextNote note in notes)
                {
                    bool match = false;
                    if (schema != null)
                    {
                        try
                        {
                            Entity ent = note.GetEntity(schema);
                            if (ent.IsValid()) match = true;
                        }
                        catch { }
                    }

                    if (!match)
                    {
                        TextNoteType? tType = doc.GetElement(note.GetTypeId()) as TextNoteType;
                        string typeName = tType?.Name ?? string.Empty;
                        string text = note.Text ?? string.Empty;

                        if (typeName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("Пирог", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("Отметк", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("Ось", StringComparison.OrdinalIgnoreCase) ||
                            typeName.Contains("Табл", StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                        else if (text.Contains("мембрана", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("стяжка", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("гравий", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Балласт", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("геотекстиль", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("пенополистирол", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Керамзитобетон", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Инверсионная", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Теплоизоляция", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Пароизоляционная", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("плита покрытия", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Покрытие пола", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("минеральная вата", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("керамогранит", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Штукатурка", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Ведомость", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("Состав", StringComparison.OrdinalIgnoreCase) ||
                                 Regex.IsMatch(text, @"^–\s*\d+\s*мм$") ||
                                 Regex.IsMatch(text, @"^[±+-]\d+,\d{3}$"))
                        {
                            match = true;
                        }
                    }

                    if (match)
                    {
                        toDelete.Add(note.Id);
                    }
                }

                // 2. Поиск и удаление CurveElement (DetailCurve)
                var curves = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(CurveElement))
                    .Cast<CurveElement>()
                    .ToList();

                foreach (CurveElement ce in curves)
                {
                    bool match = false;
                    if (schema != null)
                    {
                        try
                        {
                            Entity ent = ce.GetEntity(schema);
                            if (ent.IsValid()) match = true;
                        }
                        catch { }
                    }

                    if (!match)
                    {
                        string styleName = ce.LineStyle?.Name ?? string.Empty;
                        if (styleName.StartsWith("АР_ГОСТ_", StringComparison.OrdinalIgnoreCase))
                        {
                            match = true;
                        }
                        else if (view.ViewType is ViewType.Section or ViewType.Elevation)
                        {
                            if (ce is DetailCurve dc && dc.GeometryCurve != null)
                            {
                                Curve geom = dc.GeometryCurve;
                                if (geom is Arc arc)
                                {
                                    // Окружности марок координационных осей
                                    double rMm = arc.Radius / MmToFeet;
                                    if (rMm is >= 2.0 and <= 1500.0) match = true;
                                }
                                else if (geom is Line line)
                                {
                                    double lenMm = line.Length / MmToFeet;
                                    XYZ dir = line.Direction;
                                    bool is45Deg = Math.Abs(Math.Abs(dir.Z) - Math.Sqrt(0.5)) < 0.08;
                                    bool isHoriz = Math.Abs(dir.Z) < 1e-3;
                                    bool isVert = Math.Abs(dir.X) < 1e-3 && Math.Abs(dir.Y) < 1e-3;

                                    if (is45Deg && lenMm < 2500.0) match = true;
                                    else if (isHoriz && lenMm < 20000.0) match = true;
                                    else if (isVert && lenMm < 20000.0) match = true;
                                    else if (isHoriz && styleName.Contains("Широк", StringComparison.OrdinalIgnoreCase)) match = true;
                                }
                            }
                        }
                        else if (view.ViewType is ViewType.FloorPlan or ViewType.AreaPlan or ViewType.EngineeringPlan)
                        {
                            if (ce is DetailCurve dc && dc.GeometryCurve is Line line)
                            {
                                double lenMm = line.Length / MmToFeet;
                                XYZ dir = line.Direction;
                                bool is45Deg = Math.Abs(Math.Abs(dir.X) - Math.Sqrt(0.5)) < 0.08 && Math.Abs(Math.Abs(dir.Y) - Math.Sqrt(0.5)) < 0.08;
                                bool isHoriz = Math.Abs(dir.Y) < 1e-3;
                                bool isVert = Math.Abs(dir.X) < 1e-3;

                                if (is45Deg && lenMm < 2500.0) match = true;
                                else if ((isHoriz || isVert) && lenMm < 60000.0 &&
                                         (styleName.Contains("Тонк", StringComparison.OrdinalIgnoreCase) ||
                                          styleName.Contains("Thin", StringComparison.OrdinalIgnoreCase) ||
                                          string.IsNullOrEmpty(styleName)))
                                {
                                    match = true;
                                }
                            }
                        }
                    }

                    if (match)
                    {
                        toDelete.Add(ce.Id);
                    }
                }

                if (toDelete.Count > 0)
                {
                    doc.Delete(toDelete);
                }
            }
            catch { }
        }

        public static void TagGostElement(Element element, string tag)
        {
            try
            {
                Schema schema = GetOrCreateGostSchema();
                Entity entity = new Entity(schema);
                entity.Set("Tag", tag);
                element.SetEntity(entity);
            }
            catch { }

            try
            {
                Parameter? param = element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (param is { IsReadOnly: false })
                {
                    param.Set(tag);
                }
            }
            catch { }
        }

        /// <summary>
        /// Форматирует отметку в метрах с тремя знаками по ГОСТ (0,000, +3,300, -0,900).
        /// </summary>
        public static string FormatGostElevation(double meters)
        {
            if (Math.Abs(meters) < 0.001)
            {
                return "0,000";
            }

            if (meters > 0)
            {
                return string.Format(CultureInfo.InvariantCulture, "+{0:F3}", meters).Replace('.', ',');
            }

            return string.Format(CultureInfo.InvariantCulture, "{0:F3}", meters).Replace('.', ',');
        }

        /// <summary>
        /// Создает или находит стандартный текстовый тип по ГОСТ (ISOCPEUR).
        /// </summary>
        private static ElementId GetOrCreateGostTextType(Document doc, double heightMm, bool bold, string suffix)
        {
            string typeName = $"АР_ГОСТ_{suffix}_{heightMm:F1}мм";
            TextNoteType? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .FirstOrDefault(t => t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));

            if (existing != null) return existing.Id;

            TextNoteType? baseType = new FilteredElementCollector(doc)
                .OfClass(typeof(TextNoteType))
                .Cast<TextNoteType>()
                .FirstOrDefault();

            if (baseType == null) return ElementId.InvalidElementId;

            try
            {
                TextNoteType newType = (TextNoteType)baseType.Duplicate(typeName);
                Parameter? sizeParam = newType.get_Parameter(BuiltInParameter.TEXT_SIZE);
                if (sizeParam is { IsReadOnly: false })
                {
                    sizeParam.Set(heightMm * MmToFeet);
                }

                Parameter? fontParam = newType.get_Parameter(BuiltInParameter.TEXT_FONT);
                if (fontParam is { IsReadOnly: false })
                {
                    fontParam.Set(SectionGostSettings.Load().GostFontName);
                }

                Parameter? boldParam = newType.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD);
                if (boldParam is { IsReadOnly: false })
                {
                    boldParam.Set(bold ? 1 : 0);
                }

                Parameter? bgParam = newType.get_Parameter(BuiltInParameter.TEXT_BACKGROUND);
                if (bgParam is { IsReadOnly: false })
                {
                    bgParam.Set(1); // Transparent
                }

                return newType.Id;
            }
            catch
            {
                return baseType.Id;
            }
        }

        private static GraphicsStyle? GetWideLineStyle(Document doc)
        {
            try
            {
                Category linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                foreach (Category subCat in linesCat.SubCategories)
                {
                    if (subCat.Name.Contains("Широк", StringComparison.OrdinalIgnoreCase) ||
                        subCat.Name.Contains("Основн", StringComparison.OrdinalIgnoreCase) ||
                        subCat.Name.Contains("Wide", StringComparison.OrdinalIgnoreCase) ||
                        subCat.Name.Contains("Земл", StringComparison.OrdinalIgnoreCase))
                    {
                        return subCat.GetGraphicsStyle(GraphicsStyleType.Projection);
                    }
                }
            }
            catch { }
            return null;
        }

        private static GraphicsStyle? GetThinLineStyle(Document doc)
        {
            try
            {
                Category linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                foreach (Category subCat in linesCat.SubCategories)
                {
                    if (subCat.Name.Contains("Тонк", StringComparison.OrdinalIgnoreCase) ||
                        subCat.Name.Contains("Thin", StringComparison.OrdinalIgnoreCase))
                    {
                        return subCat.GetGraphicsStyle(GraphicsStyleType.Projection);
                    }
                }
            }
            catch { }
            return null;
        }
    }
}

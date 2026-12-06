using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RevitApp = Autodesk.Revit.ApplicationServices.Application;

namespace RevitViewPlacer
{
    /// <summary>
    /// Автоматический генератор параметрических семейств и типов фундаментов для Revit 2026 (.NET 8):
    /// 1. Столбчатый фундамент (OST_StructuralFoundation) — «Фундамент_Столбчатый_Авто.rfa»
    ///    с параметрами типа Длина, Ширина, Толщина (верх подошвы на Z = 0, выдавливание вниз на -Толщина,
    ///    привязка 4 граней к опорным плоскостям EQ, бетонный материал со штриховкой).
    /// 2. Линейный ленточный фундамент (OST_StructuralFoundation) — «Фундамент_Ленточный_Авто.rfa»
    ///    на основе шаблонной модели по линии с параметрами Длина (экземпляр), Ширина, Высота.
    /// 3. Тип фундаментной плиты (FloorType) — «ФП_400мм_Авто (Фундаментная плита)»
    ///    с монолитной бетонной структурой 400 мм при отсутствии в проекте типов фундаментных плит.
    /// </summary>
    public static class AutoFoundationFamilyBuilder
    {
        public const string AutoIsolatedFamilyName = "Фундамент_Столбчатый_Авто";
        public const string AutoStripFamilyName = "Фундамент_Ленточный_Авто";
        public const string AutoSlabFloorTypeName = "ФП_400мм_Авто (Фундаментная плита)";

        private static double MmToFeet(double mm) =>
            UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);

        /// <summary>
        /// Возвращает существующее или автоматически создаёт параметрическое семейство столбчатого фундамента
        /// категории OST_StructuralFoundation и загружает его в проект (вызывается ВНУТРИ открытой транзакции doc).
        /// </summary>
        public static FamilySymbol EnsureIsolatedFoundationFamily(Document doc, double defaultThicknessMm = 400.0)
        {
            // 1. Проверяем, не загружено ли уже наше автосемейство
            FamilySymbol? existingAuto = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.FamilyName.Equals(AutoIsolatedFamilyName, StringComparison.OrdinalIgnoreCase));

            if (existingAuto != null)
            {
                if (!existingAuto.IsActive) existingAuto.Activate();
                return existingAuto;
            }

            // 2. Ищем шаблон семейства (.rft)
            string? templatePath = ResolveIsolatedTemplatePath(doc.Application, out bool needsRecategorize);
            if (string.IsNullOrWhiteSpace(templatePath))
            {
                throw new InvalidOperationException(
                    "Не удалось найти системный шаблон семейства Revit (.rft) для автосоздания столбчатого фундамента.\n" +
                    "Проверьте наличие папки Family Templates в настройках Revit или загрузите семейство из каталога ТЕХНОНИКОЛЬ.");
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "RevitViewPlacer_AutoFamilies");
            Directory.CreateDirectory(tempDir);
            string tempRfaPath = Path.Combine(tempDir, AutoIsolatedFamilyName + ".rfa");

            Document? famDoc = null;
            try
            {
                famDoc = doc.Application.NewFamilyDocument(templatePath);
                BuildParametricIsolatedFootingGeometry(famDoc, needsRecategorize, defaultThicknessMm);

                SaveAsOptions saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
                famDoc.SaveAs(tempRfaPath, saveOpts);
            }
            finally
            {
                if (famDoc != null)
                {
                    try { famDoc.Close(false); } catch { }
                }
            }

            // Загружаем .rfa в активный документ (внутри текущей транзакции)
            bool loaded = doc.LoadFamily(tempRfaPath, new AutoFamilyLoadOptions(), out Family? loadedFamily);
            if (!loaded || loadedFamily == null)
            {
                loadedFamily = new FilteredElementCollector(doc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(AutoIsolatedFamilyName, StringComparison.OrdinalIgnoreCase));
            }

            if (loadedFamily == null)
            {
                throw new InvalidOperationException($"Не удалось загрузить автоматически созданное семейство «{AutoIsolatedFamilyName}» в проект.");
            }

            ElementId? firstSymId = loadedFamily.GetFamilySymbolIds().FirstOrDefault();
            if (firstSymId == null || doc.GetElement(firstSymId) is not FamilySymbol sym)
            {
                throw new InvalidOperationException($"В автоматически созданном семействе «{AutoIsolatedFamilyName}» не найдено ни одного типоразмера.");
            }

            if (!sym.IsActive) sym.Activate();
            return sym;
        }

        /// <summary>
        /// Автоматически создаёт линейное семейство ленточного фундамента категории OST_StructuralFoundation
        /// (вызывается ВНУТРИ открытой транзакции doc).
        /// </summary>
        public static FamilySymbol EnsureLineBasedStripFoundationFamily(
            Document doc,
            double defaultWidthMm = 400.0,
            double defaultHeightMm = 600.0)
        {
            FamilySymbol? existingAuto = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.FamilyName.Equals(AutoStripFamilyName, StringComparison.OrdinalIgnoreCase));

            if (existingAuto != null)
            {
                if (!existingAuto.IsActive) existingAuto.Activate();
                return existingAuto;
            }

            string? templatePath = ResolveLineBasedTemplatePath(doc.Application);
            if (string.IsNullOrWhiteSpace(templatePath))
            {
                throw new InvalidOperationException(
                    "Не удалось найти шаблон семейства на основе линии (.rft) для автосоздания линейного ленточного фундамента.\n" +
                    "Используйте вариант «Фундаментная несущая стена (Wall)» или загрузите семейство вручную.");
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "RevitViewPlacer_AutoFamilies");
            Directory.CreateDirectory(tempDir);
            string tempRfaPath = Path.Combine(tempDir, AutoStripFamilyName + ".rfa");

            Document? famDoc = null;
            try
            {
                famDoc = doc.Application.NewFamilyDocument(templatePath);
                BuildParametricLineStripGeometry(famDoc, defaultWidthMm, defaultHeightMm);

                SaveAsOptions saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
                famDoc.SaveAs(tempRfaPath, saveOpts);
            }
            finally
            {
                if (famDoc != null)
                {
                    try { famDoc.Close(false); } catch { }
                }
            }

            bool loaded = doc.LoadFamily(tempRfaPath, new AutoFamilyLoadOptions(), out Family? loadedFamily);
            if (!loaded || loadedFamily == null)
            {
                loadedFamily = new FilteredElementCollector(doc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(AutoStripFamilyName, StringComparison.OrdinalIgnoreCase));
            }

            if (loadedFamily == null)
            {
                throw new InvalidOperationException($"Не удалось загрузить автоматически созданное семейство «{AutoStripFamilyName}» в проект.");
            }

            ElementId? firstSymId = loadedFamily.GetFamilySymbolIds().FirstOrDefault();
            if (firstSymId == null || doc.GetElement(firstSymId) is not FamilySymbol sym)
            {
                throw new InvalidOperationException($"В семействе «{AutoStripFamilyName}» не найдено типоразмеров.");
            }

            if (!sym.IsActive) sym.Activate();
            return sym;
        }

        /// <summary>
        /// Возвращает существующий тип фундаментной плиты или автоматически создаёт новый бетонный FloorType
        /// «ФП_400мм_Авто (Фундаментная плита)» дублированием базового FloorType (вызывается ВНУТРИ транзакции doc).
        /// </summary>
        public static FloorType EnsureFoundationSlabFloorType(Document doc, double thicknessMm = 400.0)
        {
            List<FloorType> allFloorTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(FloorType))
                .Cast<FloorType>()
                .ToList();

            FloorType? existingAuto = allFloorTypes.FirstOrDefault(
                ft => ft.Name.Equals(AutoSlabFloorTypeName, StringComparison.OrdinalIgnoreCase));
            if (existingAuto != null) return existingAuto;

            FloorType? baseType = allFloorTypes.FirstOrDefault(ft => ft.IsFoundationSlab)
                                  ?? allFloorTypes.FirstOrDefault(ft => ft.GetCompoundStructure() != null)
                                  ?? allFloorTypes.FirstOrDefault();

            if (baseType == null)
            {
                throw new InvalidOperationException(
                    "В проекте нет ни одного системного типа перекрытия (FloorType), от которого можно создать фундаментную плиту.\n" +
                    "Загрузите плиту из встроенного каталога ТЕХНОНИКОЛЬ.");
            }

            if (baseType.Duplicate(AutoSlabFloorTypeName) is not FloorType created)
            {
                return baseType;
            }

            try
            {
                ElementId concreteMatId = GetOrCreateConcreteMaterialId(doc);
                CompoundStructure cs = CompoundStructure.CreateSingleLayerCompoundStructure(
                    MaterialFunctionAssignment.Structure,
                    MmToFeet(Math.Max(150.0, thicknessMm)),
                    concreteMatId);
                cs.StructuralMaterialIndex = 0;
                created.SetCompoundStructure(cs);
            }
            catch
            {
                // Если структура недоступна для редактирования — используем дубликат как есть
            }

            return created;
        }

        #region Построение параметрической геометрии в Family Editor

        private static void BuildParametricIsolatedFootingGeometry(
            Document famDoc,
            bool needsRecategorize,
            double defaultThicknessMm)
        {
            double defaultLenFt = MmToFeet(1200.0);
            double defaultWidFt = MmToFeet(1200.0);
            double defaultThkFt = MmToFeet(Math.Max(150.0, defaultThicknessMm));
            double halfL = defaultLenFt * 0.5;
            double halfW = defaultWidFt * 0.5;

            using Transaction tx = new Transaction(famDoc, "Создание параметрического столбчатого фундамента");
            tx.Start();

            // 1. Категория OST_StructuralFoundation и бетонный тип материала конструкции
            if (needsRecategorize)
            {
                try
                {
                    Category? foundCat = famDoc.Settings.Categories.get_Item(BuiltInCategory.OST_StructuralFoundation);
                    if (foundCat != null) famDoc.OwnerFamily.FamilyCategory = foundCat;
                }
                catch { }
            }

            try
            {
                Parameter? smt = famDoc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_STRUCT_MATERIAL_TYPE);
                if (smt is { IsReadOnly: false }) smt.Set((int)StructuralMaterialType.Concrete);
            }
            catch { }

            FamilyManager famMgr = famDoc.FamilyManager;
            if (famMgr.CurrentType == null)
            {
                famMgr.NewType($"ФМ-Базовый (1200x1200x{Math.Round(defaultThicknessMm):0})");
            }
            else
            {
                try { famMgr.RenameCurrentType($"ФМ-Базовый (1200x1200x{Math.Round(defaultThicknessMm):0})"); } catch { }
            }

            // 2. Получаем или создаём параметры типа: Длина, Ширина, Толщина (Revit 2026: GroupTypeId + SpecTypeId)
            FamilyParameter paramLen = GetOrCreateLengthFamilyParam(
                famMgr,
                BuiltInParameter.STRUCTURAL_FOUNDATION_LENGTH,
                ["Длина", "Length", "Длина фундамента"],
                "Длина",
                defaultLenFt);

            FamilyParameter paramWid = GetOrCreateLengthFamilyParam(
                famMgr,
                BuiltInParameter.STRUCTURAL_FOUNDATION_WIDTH,
                ["Ширина", "Width", "Ширина фундамента"],
                "Ширина",
                defaultWidFt);

            FamilyParameter paramThk = GetOrCreateLengthFamilyParam(
                famMgr,
                BuiltInParameter.STRUCTURAL_FOUNDATION_THICKNESS,
                ["Толщина фундамента", "Толщина", "Foundation Thickness", "Thickness"],
                "Толщина",
                defaultThkFt);

            // 3. Находим план опорного уровня (Z = 0) и центральные опорные плоскости
            ViewPlan? planView = new FilteredElementCollector(famDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);

            if (planView == null)
            {
                throw new InvalidOperationException("В шаблоне семейства не найден опорный план (FloorPlan).");
            }

            List<ReferencePlane> existingPlanes = new FilteredElementCollector(famDoc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .ToList();

            ReferencePlane? centerLR = existingPlanes.FirstOrDefault(rp =>
                Math.Abs(Math.Abs(rp.Normal.X) - 1.0) < 0.02 && Math.Abs(rp.BubbleEnd.X) < 1e-4);
            ReferencePlane? centerFB = existingPlanes.FirstOrDefault(rp =>
                Math.Abs(Math.Abs(rp.Normal.Y) - 1.0) < 0.02 && Math.Abs(rp.BubbleEnd.Y) < 1e-4);

            // 4. Создаём 4 габаритные опорные плоскости (Лево, Право, Перед, Зад)
            double extMargin = 1.5;
            ReferencePlane rpLeft = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(-halfL, -halfW - extMargin, 0.0),
                new XYZ(-halfL,  halfW + extMargin, 0.0),
                XYZ.BasisZ, planView);
            rpLeft.Name = "Лево";

            ReferencePlane rpRight = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(halfL, -halfW - extMargin, 0.0),
                new XYZ(halfL,  halfW + extMargin, 0.0),
                XYZ.BasisZ, planView);
            rpRight.Name = "Право";

            ReferencePlane rpFront = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(-halfL - extMargin, -halfW, 0.0),
                new XYZ( halfL + extMargin, -halfW, 0.0),
                XYZ.BasisZ, planView);
            rpFront.Name = "Перед";

            ReferencePlane rpBack = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(-halfL - extMargin, halfW, 0.0),
                new XYZ( halfL + extMargin, halfW, 0.0),
                XYZ.BasisZ, planView);
            rpBack.Name = "Зад";

            famDoc.Regenerate();

            // 5. Размеры EQ и габаритные размеры Длина / Ширина на опорных плоскостях
            if (centerLR != null)
            {
                ReferenceArray raEqX = new ReferenceArray();
                raEqX.Append(rpLeft.GetReference());
                raEqX.Append(centerLR.GetReference());
                raEqX.Append(rpRight.GetReference());
                Dimension eqX = famDoc.FamilyCreate.NewDimension(
                    planView,
                    Line.CreateBound(new XYZ(-halfL, halfW + 0.8, 0.0), new XYZ(halfL, halfW + 0.8, 0.0)),
                    raEqX);
                eqX.AreSegmentsEqual = true;
            }

            ReferenceArray raLen = new ReferenceArray();
            raLen.Append(rpLeft.GetReference());
            raLen.Append(rpRight.GetReference());
            Dimension dimLen = famDoc.FamilyCreate.NewDimension(
                planView,
                Line.CreateBound(new XYZ(-halfL, halfW + 1.4, 0.0), new XYZ(halfL, halfW + 1.4, 0.0)),
                raLen);
            AssignDimensionLabelSafe(famMgr, dimLen, paramLen, "Длина", defaultLenFt);

            if (centerFB != null)
            {
                ReferenceArray raEqY = new ReferenceArray();
                raEqY.Append(rpFront.GetReference());
                raEqY.Append(centerFB.GetReference());
                raEqY.Append(rpBack.GetReference());
                Dimension eqY = famDoc.FamilyCreate.NewDimension(
                    planView,
                    Line.CreateBound(new XYZ(halfL + 0.8, -halfW, 0.0), new XYZ(halfL + 0.8, halfW, 0.0)),
                    raEqY);
                eqY.AreSegmentsEqual = true;
            }

            ReferenceArray raWid = new ReferenceArray();
            raWid.Append(rpFront.GetReference());
            raWid.Append(rpBack.GetReference());
            Dimension dimWid = famDoc.FamilyCreate.NewDimension(
                planView,
                Line.CreateBound(new XYZ(halfL + 1.4, -halfW, 0.0), new XYZ(halfL + 1.4, halfW, 0.0)),
                raWid);
            AssignDimensionLabelSafe(famMgr, dimWid, paramWid, "Ширина", defaultWidFt);

            // 6. Создаём 3D-выдавливание от Z = 0 ВНИЗ (-Z) на глубину +Толщина!
            // Использование плоскости с нормалью -Z позволяет связать EXTRUSION_END_PARAM напрямую
            // с положительным параметром «Толщина» без формул и привязок на фасадах.
            SketchPlane downSketchPlane = SketchPlane.Create(
                famDoc,
                Plane.CreateByNormalAndOrigin(-XYZ.BasisZ, XYZ.Zero));

            XYZ p0 = new XYZ(-halfL, -halfW, 0.0);
            XYZ p1 = new XYZ( halfL, -halfW, 0.0);
            XYZ p2 = new XYZ( halfL,  halfW, 0.0);
            XYZ p3 = new XYZ(-halfL,  halfW, 0.0);

            CurveArray rectLoop = new CurveArray();
            rectLoop.Append(Line.CreateBound(p0, p1));
            rectLoop.Append(Line.CreateBound(p1, p2));
            rectLoop.Append(Line.CreateBound(p2, p3));
            rectLoop.Append(Line.CreateBound(p3, p0));

            CurveArrArray profile = new CurveArrArray();
            profile.Append(rectLoop);

            Extrusion ext = famDoc.FamilyCreate.NewExtrusion(true, profile, downSketchPlane, defaultThkFt);
            ext.StartOffset = 0.0;
            ext.EndOffset = defaultThkFt;

            famDoc.Regenerate();

            // 7. Привязываем все 4 боковые грани выдавливания к опорным плоскостям (замок!)
            LockExtrusionSideFaces(famDoc, planView, ext, rpLeft, rpRight, rpFront, rpBack);

            // 8. Связываем глубину выдавливания (EXTRUSION_END_PARAM) с параметром «Толщина»
            Parameter? endParam = ext.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM);
            if (endParam != null && famMgr.CanElementParameterBeAssociated(endParam))
            {
                try
                {
                    famMgr.AssociateElementParameterToFamilyParameter(endParam, paramThk);
                }
                catch
                {
                    FamilyParameter customThk = EnsureUniqueLengthParam(famMgr, "Толщина", defaultThkFt);
                    famMgr.AssociateElementParameterToFamilyParameter(endParam, customThk);
                }
            }

            // 9. Назначаем бетонный материал (с диагональной штриховкой для разрезов)
            AssignConcreteMaterialToExtrusion(famDoc, famMgr, ext);

            famDoc.Regenerate();
            tx.Commit();
        }

        private static void BuildParametricLineStripGeometry(
            Document famDoc,
            double defaultWidthMm,
            double defaultHeightMm)
        {
            double widFt = MmToFeet(Math.Max(150.0, defaultWidthMm));
            double hgtFt = MmToFeet(Math.Max(150.0, defaultHeightMm));
            double halfW = widFt * 0.5;

            using Transaction tx = new Transaction(famDoc, "Создание параметрического ленточного фундамента");
            tx.Start();

            try
            {
                Category? foundCat = famDoc.Settings.Categories.get_Item(BuiltInCategory.OST_StructuralFoundation);
                if (foundCat != null) famDoc.OwnerFamily.FamilyCategory = foundCat;
            }
            catch { }

            try
            {
                Parameter? smt = famDoc.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_STRUCT_MATERIAL_TYPE);
                if (smt is { IsReadOnly: false }) smt.Set((int)StructuralMaterialType.Concrete);
            }
            catch { }

            FamilyManager famMgr = famDoc.FamilyManager;
            if (famMgr.CurrentType == null)
            {
                famMgr.NewType($"ФЛ-Авто ({Math.Round(defaultWidthMm):0}x{Math.Round(defaultHeightMm):0})");
            }
            else
            {
                try { famMgr.RenameCurrentType($"ФЛ-Авто ({Math.Round(defaultWidthMm):0}x{Math.Round(defaultHeightMm):0})"); } catch { }
            }

            FamilyParameter paramWid = GetOrCreateLengthFamilyParam(
                famMgr,
                BuiltInParameter.STRUCTURAL_FOUNDATION_WIDTH,
                ["Ширина", "Width"],
                "Ширина",
                widFt);

            FamilyParameter paramHgt = GetOrCreateLengthFamilyParam(
                famMgr,
                BuiltInParameter.STRUCTURAL_FOUNDATION_THICKNESS,
                ["Толщина фундамента", "Высота", "Толщина", "Foundation Thickness", "Height"],
                "Высота",
                hgtFt);

            ViewPlan? planView = new FilteredElementCollector(famDoc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);

            if (planView == null)
            {
                throw new InvalidOperationException("В линейном шаблоне семейства не найден опорный план.");
            }

            // В шаблоне line-based уже есть 2 вертикальные плоскости по X (Left в X=0 и Right в X=Length) и горизонтальная по Y=0
            List<ReferencePlane> existingPlanes = new FilteredElementCollector(famDoc)
                .OfClass(typeof(ReferencePlane))
                .Cast<ReferencePlane>()
                .ToList();

            List<ReferencePlane> xPlanes = existingPlanes
                .Where(rp => Math.Abs(Math.Abs(rp.Normal.X) - 1.0) < 0.02)
                .OrderBy(rp => rp.BubbleEnd.X)
                .ToList();

            ReferencePlane? centerFB = existingPlanes.FirstOrDefault(rp =>
                Math.Abs(Math.Abs(rp.Normal.Y) - 1.0) < 0.02 && Math.Abs(rp.BubbleEnd.Y) < 1e-4);

            ReferencePlane? rpStart = xPlanes.FirstOrDefault();
            ReferencePlane? rpEnd = xPlanes.Count >= 2 ? xPlanes.Last() : null;

            double x0 = rpStart?.BubbleEnd.X ?? 0.0;
            double x1 = rpEnd?.BubbleEnd.X ?? MmToFeet(3000.0);
            if (Math.Abs(x1 - x0) < 0.1) x1 = x0 + MmToFeet(3000.0);

            ReferencePlane rpFront = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(x0 - 1.0, -halfW, 0.0),
                new XYZ(x1 + 1.0, -halfW, 0.0),
                XYZ.BasisZ, planView);
            rpFront.Name = "Перед";

            ReferencePlane rpBack = famDoc.FamilyCreate.NewReferencePlane(
                new XYZ(x0 - 1.0, halfW, 0.0),
                new XYZ(x1 + 1.0, halfW, 0.0),
                XYZ.BasisZ, planView);
            rpBack.Name = "Зад";

            famDoc.Regenerate();

            if (centerFB != null)
            {
                ReferenceArray raEqY = new ReferenceArray();
                raEqY.Append(rpFront.GetReference());
                raEqY.Append(centerFB.GetReference());
                raEqY.Append(rpBack.GetReference());
                Dimension eqY = famDoc.FamilyCreate.NewDimension(
                    planView,
                    Line.CreateBound(new XYZ((x0 + x1) * 0.5, -halfW, 0.0), new XYZ((x0 + x1) * 0.5, halfW, 0.0)),
                    raEqY);
                eqY.AreSegmentsEqual = true;
            }

            ReferenceArray raWid = new ReferenceArray();
            raWid.Append(rpFront.GetReference());
            raWid.Append(rpBack.GetReference());
            Dimension dimWid = famDoc.FamilyCreate.NewDimension(
                planView,
                Line.CreateBound(new XYZ(x1 + 0.8, -halfW, 0.0), new XYZ(x1 + 0.8, halfW, 0.0)),
                raWid);
            AssignDimensionLabelSafe(famMgr, dimWid, paramWid, "Ширина", widFt);

            SketchPlane downSketchPlane = SketchPlane.Create(
                famDoc,
                Plane.CreateByNormalAndOrigin(-XYZ.BasisZ, XYZ.Zero));

            CurveArray rectLoop = new CurveArray();
            rectLoop.Append(Line.CreateBound(new XYZ(x0, -halfW, 0.0), new XYZ(x1, -halfW, 0.0)));
            rectLoop.Append(Line.CreateBound(new XYZ(x1, -halfW, 0.0), new XYZ(x1,  halfW, 0.0)));
            rectLoop.Append(Line.CreateBound(new XYZ(x1,  halfW, 0.0), new XYZ(x0,  halfW, 0.0)));
            rectLoop.Append(Line.CreateBound(new XYZ(x0,  halfW, 0.0), new XYZ(x0, -halfW, 0.0)));

            CurveArrArray profile = new CurveArrArray();
            profile.Append(rectLoop);

            Extrusion ext = famDoc.FamilyCreate.NewExtrusion(true, profile, downSketchPlane, hgtFt);
            ext.StartOffset = 0.0;
            ext.EndOffset = hgtFt;

            famDoc.Regenerate();

            LockExtrusionSideFaces(famDoc, planView, ext, rpStart, rpEnd, rpFront, rpBack);

            Parameter? endParam = ext.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM);
            if (endParam != null && famMgr.CanElementParameterBeAssociated(endParam))
            {
                try
                {
                    famMgr.AssociateElementParameterToFamilyParameter(endParam, paramHgt);
                }
                catch
                {
                    FamilyParameter customHgt = EnsureUniqueLengthParam(famMgr, "Высота", hgtFt);
                    famMgr.AssociateElementParameterToFamilyParameter(endParam, customHgt);
                }
            }

            AssignConcreteMaterialToExtrusion(famDoc, famMgr, ext);

            famDoc.Regenerate();
            tx.Commit();
        }

        private static void LockExtrusionSideFaces(
            Document famDoc,
            ViewPlan planView,
            Extrusion ext,
            ReferencePlane? rpLeft,
            ReferencePlane? rpRight,
            ReferencePlane? rpFront,
            ReferencePlane? rpBack)
        {
            Options opt = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true
            };

            GeometryElement? geom = ext.get_Geometry(opt);
            if (geom == null) return;

            foreach (GeometryObject obj in geom)
            {
                if (obj is not Solid solid || solid.Volume <= 1e-9) continue;

                foreach (Face face in solid.Faces)
                {
                    if (face is not PlanarFace pf || pf.Reference == null) continue;
                    XYZ n = pf.FaceNormal;

                    try
                    {
                        if (rpLeft != null && n.X < -0.9)
                            famDoc.FamilyCreate.NewAlignment(planView, rpLeft.GetReference(), pf.Reference);
                        else if (rpRight != null && n.X > 0.9)
                            famDoc.FamilyCreate.NewAlignment(planView, rpRight.GetReference(), pf.Reference);
                        else if (rpFront != null && n.Y < -0.9)
                            famDoc.FamilyCreate.NewAlignment(planView, rpFront.GetReference(), pf.Reference);
                        else if (rpBack != null && n.Y > 0.9)
                            famDoc.FamilyCreate.NewAlignment(planView, rpBack.GetReference(), pf.Reference);
                    }
                    catch { }
                }
            }
        }

        private static FamilyParameter GetOrCreateLengthFamilyParam(
            FamilyManager famMgr,
            BuiltInParameter bip,
            string[] existingNames,
            string createName,
            double defaultValueFt)
        {
            // 1. По BuiltInParameter (если шаблон уже содержит встроенные Длина/Ширина/Толщина фундамента)
            foreach (FamilyParameter fp in famMgr.Parameters)
            {
                if (fp.IsInstance || fp.IsReadOnly || fp.StorageType != StorageType.Double) continue;
                if (fp.Definition is InternalDefinition idef && idef.BuiltInParameter == bip)
                {
                    try { famMgr.Set(fp, defaultValueFt); } catch { }
                    return fp;
                }
            }

            // 2. По имени
            foreach (string name in existingNames)
            {
                foreach (FamilyParameter fp in famMgr.Parameters)
                {
                    if (fp.IsInstance || fp.IsReadOnly || fp.StorageType != StorageType.Double) continue;
                    if (fp.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        try { famMgr.Set(fp, defaultValueFt); } catch { }
                        return fp;
                    }
                }
            }

            // 3. Создаём новый параметр типа (Revit 2026: GroupTypeId.Geometry + SpecTypeId.Length)
            return EnsureUniqueLengthParam(famMgr, createName, defaultValueFt);
        }

        private static FamilyParameter EnsureUniqueLengthParam(FamilyManager famMgr, string baseName, double defaultValueFt)
        {
            string name = baseName;
            int idx = 1;
            while (HasParamWithName(famMgr, name))
            {
                name = $"{baseName}_{idx++}";
            }

            FamilyParameter fp = famMgr.AddParameter(name, GroupTypeId.Geometry, SpecTypeId.Length, isInstance: false);
            famMgr.Set(fp, defaultValueFt);
            return fp;
        }

        private static bool HasParamWithName(FamilyManager famMgr, string name)
        {
            foreach (FamilyParameter fp in famMgr.Parameters)
            {
                if (fp.Definition.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void AssignDimensionLabelSafe(
            FamilyManager famMgr,
            Dimension dim,
            FamilyParameter preferredParam,
            string fallbackCreateName,
            double defaultValueFt)
        {
            try
            {
                dim.FamilyLabel = preferredParam;
            }
            catch
            {
                FamilyParameter custom = EnsureUniqueLengthParam(famMgr, fallbackCreateName, defaultValueFt);
                dim.FamilyLabel = custom;
            }
        }

        private static void AssignConcreteMaterialToExtrusion(Document famDoc, FamilyManager famMgr, Extrusion ext)
        {
            try
            {
                ElementId concreteMatId = GetOrCreateConcreteMaterialId(famDoc);
                Parameter? extMatParam = ext.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);

                // Если в шаблоне уже есть встроенный параметр «Несущий материал» — связываем с ним
                FamilyParameter? structMatFp = null;
                foreach (FamilyParameter fp in famMgr.Parameters)
                {
                    if (fp.Definition is InternalDefinition idef &&
                        idef.BuiltInParameter == BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)
                    {
                        structMatFp = fp;
                        break;
                    }
                }

                if (structMatFp != null && extMatParam != null && famMgr.CanElementParameterBeAssociated(extMatParam))
                {
                    try { famMgr.Set(structMatFp, concreteMatId); } catch { }
                    try { famMgr.AssociateElementParameterToFamilyParameter(extMatParam, structMatFp); } catch { }
                }
                else if (extMatParam is { IsReadOnly: false })
                {
                    extMatParam.Set(concreteMatId);
                }
            }
            catch { }
        }

        private static ElementId GetOrCreateConcreteMaterialId(Document doc)
        {
            Material? existing = new FilteredElementCollector(doc)
                .OfClass(typeof(Material))
                .Cast<Material>()
                .FirstOrDefault(m =>
                    m.Name.Contains("бетон", StringComparison.OrdinalIgnoreCase) ||
                    m.Name.Contains("concrete", StringComparison.OrdinalIgnoreCase));

            if (existing != null) return existing.Id;

            ElementId matId = Material.Create(doc, "Бетон монолитный (Фундамент)");
            if (doc.GetElement(matId) is Material mat)
            {
                mat.Color = new Color(185, 185, 185);
                try
                {
                    FillPatternElement? diagPat = new FilteredElementCollector(doc)
                        .OfClass(typeof(FillPatternElement))
                        .Cast<FillPatternElement>()
                        .FirstOrDefault(fp =>
                        {
                            FillPattern p = fp.GetFillPattern();
                            return p.Target == FillPatternTarget.Drafting && !p.IsSolidFill &&
                                   (fp.Name.Contains("бетон", StringComparison.OrdinalIgnoreCase) ||
                                    fp.Name.Contains("concrete", StringComparison.OrdinalIgnoreCase) ||
                                    fp.Name.Contains("диагон", StringComparison.OrdinalIgnoreCase) ||
                                    fp.Name.Contains("diagonal", StringComparison.OrdinalIgnoreCase));
                        });

                    if (diagPat != null)
                    {
                        mat.CutForegroundPatternId = diagPat.Id;
                        mat.CutForegroundPatternColor = new Color(0, 0, 0);
                    }
                }
                catch { }
            }

            return matId;
        }

        #endregion

        #region Поиск системных шаблонов .rft

        private static string? ResolveIsolatedTemplatePath(RevitApp app, out bool needsRecategorize)
        {
            needsRecategorize = false;
            List<string> searchRoots = CollectTemplateSearchRoots(app);

            string[] structuralPatterns =
            [
                "*фундамент несущей конструкции*.rft",
                "*Structural Foundation*.rft",
                "*фундамент*.rft",
                "*Foundation*.rft"
            ];

            foreach (string root in searchRoots)
            {
                foreach (string pattern in structuralPatterns)
                {
                    string? found = FindBestTemplateInRoot(root, pattern);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        needsRecategorize = false;
                        return found;
                    }
                }
            }

            // Резервный вариант: типовая модель (Generic Model) с последующей сменой категории на OST_StructuralFoundation
            string[] genericPatterns =
            [
                "Метрическая система, типовая модель.rft",
                "Metric Generic Model.rft",
                "*типовая модель.rft",
                "*Generic Model.rft"
            ];

            foreach (string root in searchRoots)
            {
                foreach (string pattern in genericPatterns)
                {
                    string? found = FindBestTemplateInRoot(root, pattern);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        needsRecategorize = true;
                        return found;
                    }
                }
            }

            return null;
        }

        private static string? ResolveLineBasedTemplatePath(RevitApp app)
        {
            List<string> searchRoots = CollectTemplateSearchRoots(app);
            string[] linePatterns =
            [
                "*типовая модель на основе линий*.rft",
                "*Generic Model line based*.rft",
                "*на основе линий*.rft",
                "*line based*.rft"
            ];

            foreach (string root in searchRoots)
            {
                foreach (string pattern in linePatterns)
                {
                    string? found = FindBestTemplateInRoot(root, pattern);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }

            return null;
        }

        private static List<string> CollectTemplateSearchRoots(RevitApp app)
        {
            List<string> roots = [];

            if (!string.IsNullOrWhiteSpace(app.FamilyTemplatePath) && Directory.Exists(app.FamilyTemplatePath))
            {
                roots.Add(app.FamilyTemplatePath);
            }

            string ver = string.IsNullOrWhiteSpace(app.VersionNumber) ? "2026" : app.VersionNumber;
            string progDataBase = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Autodesk", $"RVT {ver}", "Family Templates");

            string[] langPriority = ["Russian", "English", "English_I", "English-Imperial"];
            foreach (string lang in langPriority)
            {
                string p = Path.Combine(progDataBase, lang);
                if (Directory.Exists(p)) roots.Add(p);
            }

            if (Directory.Exists(progDataBase))
            {
                roots.Add(progDataBase);
            }

            return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string? FindBestTemplateInRoot(string root, string pattern)
        {
            try
            {
                // Сначала в корне самой папки (без лишнего рекурсивного обхода подпапок)
                string? top = Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(top)) return top;

                return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private sealed class AutoFamilyLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Project;
                overwriteParameterValues = false;
                return true;
            }
        }

        #endregion
    }
}

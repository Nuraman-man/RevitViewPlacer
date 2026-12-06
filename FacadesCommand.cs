using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitViewPlacer
{
    /// <summary>
    /// Внешняя команда Revit «Фасады» (ГОСТ 21.501):
    /// Одним нажатием проверяет модель (уровни, оси, наружные стены, ТЭП),
    /// создаёт или обновляет 4 фасада (включая повёрнутые здания), оформляет графику (Цветной с RAL / Чертёж),
    /// оси, отметки без наложений, проёмы (ОК-1 / Д-2), выноски материалов, ведомость отделки и листы А3 (АР-09…АР-12)
    /// в одной TransactionGroup (единая отмена Ctrl+Z).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class FacadesCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument? uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Фасады ГОСТ 21.501", "Откройте проект Revit перед запуском команды.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            if (doc.IsFamilyDocument)
            {
                TaskDialog.Show("Фасады ГОСТ 21.501", "Команда предназначена для файла проекта (.rvt), а не редактора семейств.");
                return Result.Cancelled;
            }

            // 1. Предпроверки модели (уровни, оси, наружные стены, ТЭП) до создания каких-либо видов
            FacadesSettings settings = FacadesSettings.Load();
            FacadeModelAnalysis analysis = FacadesViewBuilder.AnalyzeModel(doc, settings);

            if (!analysis.IsValid)
            {
                TaskDialog errDlg = new TaskDialog("Фасады ГОСТ 21.501 — модель не готова")
                {
                    MainInstruction = "Невозможно создать фасады: в модели не хватает обязательных элементов.",
                    MainContent = string.Join("\n• ", analysis.BlockingErrors.Prepend(string.Empty)).Trim(),
                    MainIcon = TaskDialogIcon.TaskDialogIconWarning
                };
                errDlg.Show();
                return Result.Cancelled;
            }

            // 2. WPF-окно настроек с выводом высоты здания / этажности (ТЭП) и обязательным подтверждением
            FacadesWindow window = new FacadesWindow(doc, settings, analysis);
            try
            {
                new WindowInteropHelper(window).Owner = uiapp.MainWindowHandle;
            }
            catch { }

            if (window.ShowDialog() != true || !window.IsConfirmed)
            {
                return Result.Cancelled;
            }

            settings = window.ResultSettings;
            settings.Save();

            // Пересчитываем анализ на случай, если пользователь изменил режим ориентации (Авто <-> X/Y) в окне
            analysis = FacadesViewBuilder.AnalyzeModel(doc, settings);
            List<FacadePlanSpec> specs = FacadesViewBuilder.BuildFourFacadeSpecs(doc, analysis);

            // Находим план 1-го этажа (хост для ElevationMarker) и ViewFamilyType для фасадов
            ViewPlan? hostPlan = FindFirstFloorPlan(doc, analysis.GroundZFt);
            ViewFamilyType? elevVft = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>()
                .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.Elevation);

            if (hostPlan == null || elevVft == null)
            {
                TaskDialog.Show(
                    "Фасады ГОСТ 21.501",
                    "В проекте не найден план 1-го этажа (ViewPlan) или системный тип вида «Фасад» (ViewFamily.Elevation).");
                return Result.Failed;
            }

            // 3. Выполнение в ОДНОЙ TransactionGroup (Ctrl+Z откатывает всё целиком) с окном прогресса и лог-файлом
            Stopwatch sw = Stopwatch.StartNew();
            FacadesBatchResult batchResult = new FacadesBatchResult
            {
                LogFilePath = ResolveLogFilePath()
            };
            List<string> logLines =
            [
                $"=== Фасады ГОСТ 21.501 — запуск {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===",
                $"Проект: {doc.Title}",
                $"Высота: {analysis.BuildingHeightMeters:0.00} м, этажей: {analysis.FloorCount}, угол поворота: {analysis.OrientationAngleDeg:0.#}°",
                $"Режим графики: {settings.GraphicsMode}, предпочтительный масштаб: 1:{settings.PreferredScale}, проёмов в модели: {analysis.OpeningsCount}"
            ];

            ColumnBeamsProgressWindow progressWin = new ColumnBeamsProgressWindow("Фасады по ГОСТ 21.501 — построение и оформление");
            try
            {
                new WindowInteropHelper(progressWin).Owner = uiapp.MainWindowHandle;
                progressWin.Show();
                progressWin.Report(0, 100, "Подготовка типов ГОСТ, ведомости отделки и штампа...", forceRefresh: true);
            }
            catch { }

            try
            {
                using TransactionGroup txGroup = new TransactionGroup(doc, "Фасады по ГОСТ 21.501");
                txGroup.Start();

                TextNoteType? titleTextType = null;
                TextNoteType? bodyTextType = null;
                DimensionType? linearDimType = null;
                GraphicsStyle? wideGroundStyle = null;
                GraphicsStyle? thinAnnoStyle = null;
                FamilySymbol? titleBlockSymbol = null;
                ElementType? gostViewportType = null;
                ViewSchedule? finishSchedule = null;
                OpeningMarkRegistry markRegistry;
                GostStampData stampData = GostStampHelper.GetDefaultGostStampData(doc);

                // Подготовительная транзакция: типы текста GOST type A, размеров, отметок, штамп, ведомость отделки
                using (Transaction txPrep = new Transaction(doc, "Подготовка типов ГОСТ для фасадов"))
                {
                    SheetLayoutEngine.ConfigureSilentTransaction(txPrep);
                    txPrep.Start();

                    try
                    {
                        GostAnnotationsManager.EnsureCoreSectionSymbolsRussianInTransaction(doc);
                    }
                    catch (Exception ex)
                    {
                        logLines.Add($"[WARN] Подгрузка базовых российских символов: {ex.Message}");
                    }

                    titleTextType = FacadesAnnotationsEngine.GetOrCreateGostTextType(
                        doc, settings.TitleTextTypeName, settings.GostFontName, 3.5, bold: true, batchResult.CreatedSystemTypes);
                    bodyTextType = FacadesAnnotationsEngine.GetOrCreateGostTextType(
                        doc, settings.BodyTextTypeName, settings.GostFontName, 2.5, bold: false, batchResult.CreatedSystemTypes);

                    int annoPen = FacadesSettings.MmLineWeightToRevitPen(settings.AnnotationsLineWeightMm);
                    linearDimType = FacadesAnnotationsEngine.GetOrCreateGostLinearDimType(
                        doc, settings.DimensionTypeName, settings.GostFontName, annoPen, batchResult.CreatedSystemTypes);
                    FacadesAnnotationsEngine.GetOrCreateGostSpotElevationType(
                        doc, settings.SpotElevationTypeName, settings.GostFontName, batchResult.CreatedSystemTypes);

                    wideGroundStyle = ViewGostStyler.GetOrCreateGostLineStyle(doc, "АР_ГОСТ_Земля_Толстая", 0, 0, 0, 6);
                    thinAnnoStyle = ViewGostStyler.GetOrCreateGostLineStyle(doc, "АР_ГОСТ_Тонкая", 0, 0, 0, Math.Max(1, annoPen));

                    if (settings.PlaceOnSheets)
                    {
                        titleBlockSymbol = FacadesSheetPlacer.ResolveTitleBlockSymbol(doc, settings, batchResult.CreatedSystemTypes);
                        gostViewportType = FacadesSheetPlacer.GetOrCreateGostViewportType(doc, settings, batchResult.CreatedSystemTypes);
                    }

                    finishSchedule = FacadesOpeningsAndMaterialsEngine.FindOrCreateFinishSchedule(
                        doc, settings, titleTextType, bodyTextType, batchResult.CreatedSystemTypes);
                    if (finishSchedule != null)
                    {
                        batchResult.FinishScheduleCreatedOrUpdated = true;
                    }

                    markRegistry = FacadesOpeningsAndMaterialsEngine.BuildOpeningMarkRegistry(doc);

                    txPrep.Commit();
                }

                HashSet<long> alreadyWarnedNoRalIds = [];
                bool anyTerraceRailingVisible = false;

                // Обработка каждого из 4 фасадов в отдельной транзакции: ошибка на одном фасаде НЕ останавливает остальные!
                for (int i = 0; i < specs.Count; i++)
                {
                    if (progressWin.IsCancellationRequested)
                    {
                        batchResult.WasCancelled = true;
                        break;
                    }

                    FacadePlanSpec spec = specs[i];
                    int basePct = 10 + (i * 22);
                    progressWin.Report(basePct, 100, $"[{i + 1}/4] {spec.ViewName}: создание и графика...", forceRefresh: true);

                    FacadeItemReport itemReport = new FacadeItemReport
                    {
                        ViewName = spec.ViewName
                    };
                    batchResult.Facades.Add(itemReport);

                    using Transaction txFacade = new Transaction(doc, $"Оформление: {spec.ViewName}");
                    SheetLayoutEngine.ConfigureSilentTransaction(txFacade);

                    try
                    {
                        txFacade.Start();

                        // 1. Масштаб под лист А3 (1:100 → 1:150 → 1:200)
                        (int chosenScale, string scaleNote) = FacadesViewBuilder.ChooseBestFacadeScaleForA3(spec, analysis, settings);
                        itemReport.ChosenScale = chosenScale;
                        itemReport.ScaleNote = scaleNote;

                        // 2. Создание или обновление фасада через ElevationMarker (0 дубликатов при повторе!)
                        (ViewSection facade, bool createdNew) = FacadesViewBuilder.FindOrCreateFacadeView(
                            doc, spec, hostPlan, elevVft.Id, chosenScale);

                        itemReport.ViewId = facade.Id;
                        itemReport.ViewName = facade.Name;
                        itemReport.WasCreatedNew = createdNew;

                        // 3. Масштаб и обрезка Crop Region (3 м по сторонам, 1.5 м сверху/снизу, скрыть рамку обрезки)
                        FacadesViewBuilder.ConfigureFacadeCropAndScale(
                            facade, spec, analysis, chosenScale, settings,
                            out double uMinModel, out double uMaxModel, out double vMinModel, out double vMaxModel);
                        doc.Regenerate();

                        // 4. Графика (Цветной с RAL / Чертёж, толщины линий, Средняя + Высокая для окон/витражей, скрытие лишнего)
                        FacadesViewBuilder.ApplyFacadeGraphicsAndRal(
                            doc, facade, settings, batchResult, alreadyWarnedNoRalIds);

                        // 5. Очистка прошлых аннотаций плагина и старых подписей вида «Кровля 4495 mm» (Arial)
                        FacadesAnnotationsEngine.CleanPreviousFacadeAnnotations(doc, facade);

                        BoundingBoxXYZ cb = facade.CropBox;
                        XYZ origin = cb.Transform.Origin;
                        XYZ rightDir = facade.RightDirection.Normalize();
                        XYZ upDir = facade.UpDirection.Normalize();
                        XYZ viewDir = facade.ViewDirection.Normalize();
                        double scaleFt = FacadesViewBuilder.MmToFeet(chosenScale);

                        // 6. Утолщённая линия земли
                        FacadesAnnotationsEngine.DrawThickGroundLine(
                            doc, facade, origin, rightDir, upDir,
                            uMinModel, uMaxModel, analysis.GroundZFt,
                            scaleFt, wideGroundStyle, thinAnnoStyle);

                        // 7. Оси внизу с кружками и размерные цепочки осей (без нулевых и дубликатов)
                        (int axesShown, int axisDims) = FacadesAnnotationsEngine.ConfigureFacadeAxesAndDimensions(
                            doc, facade, spec, origin, rightDir, upDir,
                            uMinModel, uMaxModel, analysis.GroundZFt, analysis.BuildingMaxZFt,
                            scaleFt, linearDimType, settings.AddAxisDimensions);
                        itemReport.AxesShown = axesShown;
                        itemReport.AxisDimensionsAdded = axisDims;

                        // 8. Столбик высотных отметок слева со ступенчатым разведением близких (< 400 мм)
                        double leftmostU = uMinModel - (28.0 * scaleFt);
                        if (settings.AddElevationColumn && bodyTextType != null)
                        {
                            itemReport.ElevationMarksAdded = FacadesAnnotationsEngine.PlaceLeftElevationColumn(
                                doc, facade, analysis, origin, rightDir, upDir,
                                uMinModel, uMaxModel, scaleFt, bodyTextType, thinAnnoStyle, settings,
                                out leftmostU);
                        }

                        // 9. Проёмы: марки ОК-1 / Д-2 (с записью в модель), групповые размеры и отметки низа/верха
                        progressWin.Report(basePct + 8, 100, $"[{i + 1}/4] {spec.ViewName}: проёмы, марки и размеры...");
                        var openingRes = FacadesOpeningsAndMaterialsEngine.ProcessFacadeOpenings(
                            doc, facade, spec, analysis, markRegistry,
                            origin, rightDir, upDir, viewDir, scaleFt,
                            linearDimType, bodyTextType!, thinAnnoStyle, settings,
                            reportProgress: (cur, tot, msg) =>
                            {
                                int sub = tot > 0 ? (int)(8.0 * cur / tot) : 0;
                                progressWin.Report(basePct + 8 + sub, 100, msg);
                            },
                            isCancelled: () => progressWin.IsCancellationRequested);

                        itemReport.OpeningsTagged = openingRes.TaggedCount;
                        itemReport.OpeningMarksGenerated = openingRes.GeneratedMarksCount;
                        itemReport.OpeningDimensionsAdded = openingRes.DimsAdded;

                        if (progressWin.IsCancellationRequested)
                        {
                            txFacade.RollBack();
                            batchResult.WasCancelled = true;
                            break;
                        }

                        // 10. Выноски материалов (ведомость отделки 1–5) и элементы фасада (ограждение, водостоки, козырьки, вывески)
                        progressWin.Report(basePct + 16, 100, $"[{i + 1}/4] {spec.ViewName}: выноски материалов и лист А3...");
                        double rightmostU = uMaxModel + (20.0 * scaleFt);
                        if (bodyTextType != null)
                        {
                            var matRes = FacadesOpeningsAndMaterialsEngine.PlaceMaterialCalloutsAndFacadeElements(
                                doc, facade, spec, analysis,
                                origin, rightDir, upDir, viewDir,
                                uMinModel, uMaxModel, vMinModel, vMaxModel,
                                scaleFt, bodyTextType, thinAnnoStyle,
                                openingRes.OpeningBoxes, settings, batchResult);

                            itemReport.MaterialCalloutsAdded = matRes.MaterialCallouts;
                            itemReport.FacadeElementLabelsAdded = matRes.FacadeElementLabels;
                            rightmostU = matRes.RightmostU;
                            if (matRes.TerraceRailingVisibleOnFacade)
                            {
                                anyTerraceRailingVisible = true;
                            }
                        }

                        // 11. Аккуратно расширяем CropBox влево/вправо, если ступенчатые отметки или выноски вышли за базовый отступ,
                        //     сохраняя CropBoxVisible = false!
                        ExpandCropBoxHorizontallyIfNeeded(facade, leftmostU - (4.0 * scaleFt), rightmostU + (4.0 * scaleFt));
                        doc.Regenerate();

                        // 12. Размещение на листе А3 (АР-09 .. АР-12), без ручного изменения масштаба
                        if (settings.PlaceOnSheets && titleBlockSymbol != null)
                        {
                            ViewSheet? sheet = FacadesSheetPlacer.PlaceFacadeOnA3Sheet(
                                doc, facade, spec, analysis, i,
                                titleBlockSymbol, gostViewportType, finishSchedule,
                                titleTextType, bodyTextType, stampData, settings);

                            if (sheet != null)
                            {
                                itemReport.SheetNumber = sheet.SheetNumber;
                                batchResult.SheetsCreatedOrUpdated++;
                            }
                        }

                        txFacade.Commit();

                        itemReport.Succeeded = true;
                        if (createdNew) batchResult.CreatedViewsCount++;
                        else batchResult.UpdatedViewsCount++;

                        logLines.Add($"[OK] {itemReport.ViewName} ({(createdNew ? "создан" : "обновлён")}): M 1:{chosenScale}, лист {itemReport.SheetNumber}, осей {axesShown}, отметок {itemReport.ElevationMarksAdded}, проёмов {itemReport.OpeningsTagged} (нов. марок {itemReport.OpeningMarksGenerated}), выносок мат. {itemReport.MaterialCalloutsAdded}");
                    }
                    catch (Exception ex)
                    {
                        if (txFacade.HasStarted())
                        {
                            try { txFacade.RollBack(); } catch { }
                        }

                        itemReport.Succeeded = false;
                        itemReport.ErrorMessage = ex.Message;
                        logLines.Add($"[ERROR] Фасад «{spec.ViewName}»: {ex}");

                        batchResult.Warnings.Add(new FacadeIssue
                        {
                            Category = "Ошибка на фасаде",
                            Description = $"Фасад «{spec.ViewName}» пропущен из-за ошибки: {ex.Message}"
                        });
                    }
                }

                // Глобальные предупреждения по элементам фасада (терраса без ограждения, отсутствие водостоков)
                if (!batchResult.WasCancelled)
                {
                    if (analysis.HasTerraceInModel && !anyTerraceRailingVisible)
                    {
                        List<ElementId> roofOrRoomIds = FindTerraceHighlightIds(doc);
                        batchResult.Warnings.Add(new FacadeIssue
                        {
                            Category = "Нет ограждения террасы",
                            Description = "В проекте обнаружена терраса, но ограждение террасы (OST_StairsRailing) не отображается на фасадах.",
                            ElementIds = roofOrRoomIds
                        });
                        foreach (ElementId rid in roofOrRoomIds) batchResult.ProblemElementIds.Add(rid);
                    }

                    if (!analysis.HasDownspoutsInModel)
                    {
                        batchResult.Warnings.Add(new FacadeIssue
                        {
                            Category = "Нет водосточных труб",
                            Description = "В модели не найдены водосточные трубы/желоба — водоотвод на фасадах не показан."
                        });
                    }
                }

                if (batchResult.WasCancelled)
                {
                    txGroup.RollBack();
                    logLines.Add("[CANCELLED] Операция отменена пользователем, все изменения откачены.");
                }
                else
                {
                    txGroup.Assimilate();
                    progressWin.Report(100, 100, "Готово! Формирование отчёта...", forceRefresh: true);
                }
            }
            catch (Exception ex)
            {
                logLines.Add($"[FATAL] {ex}");
                WriteLogSafe(batchResult.LogFilePath, logLines);
                try { progressWin.Close(); } catch { }
                message = ex.Message;
                TaskDialog.Show("Ошибка команды «Фасады»", $"Непредвиденная ошибка:\n{ex.Message}\n\nПодробности записаны в лог:\n{batchResult.LogFilePath}");
                return Result.Failed;
            }
            finally
            {
                sw.Stop();
                batchResult.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                try { progressWin.Close(); } catch { }
            }

            if (batchResult.WasCancelled)
            {
                WriteLogSafe(batchResult.LogFilePath, logLines);
                TaskDialog.Show("Фасады ГОСТ 21.501", "Операция отменена пользователем. Все изменения откачены.");
                return Result.Cancelled;
            }

            logLines.Add($"Завершено за {batchResult.ElapsedSeconds:0.0} с. Предупреждений: {batchResult.Warnings.Count}.");
            WriteLogSafe(batchResult.LogFilePath, logLines);

            // 4. Итоговый отчёт с кнопкой «Показать в модели» для проблемных ID
            ShowFinalReportDialog(uidoc, doc, batchResult, settings);
            return Result.Succeeded;
        }

        private static ViewPlan? FindFirstFloorPlan(Document doc, double groundZFt)
        {
            List<ViewPlan> plans = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null)
                .ToList();

            if (plans.Count == 0) return null;

            return plans
                .OrderBy(p => Math.Abs(p.GenLevel.Elevation - Math.Max(0.0, groundZFt)))
                .ThenBy(p => p.GenLevel.Elevation)
                .FirstOrDefault();
        }

        private static void ExpandCropBoxHorizontallyIfNeeded(ViewSection facade, double reqMinU, double reqMaxU)
        {
            try
            {
                BoundingBoxXYZ cb = facade.CropBox;
                double newMinX = Math.Min(cb.Min.X, reqMinU);
                double newMaxX = Math.Max(cb.Max.X, reqMaxU);

                if (newMinX < cb.Min.X - 1e-3 || newMaxX > cb.Max.X + 1e-3)
                {
                    facade.CropBox = new BoundingBoxXYZ
                    {
                        Transform = cb.Transform,
                        Min = new XYZ(newMinX, cb.Min.Y, cb.Min.Z),
                        Max = new XYZ(newMaxX, cb.Max.Y, cb.Max.Z)
                    };
                    facade.CropBoxActive = true;
                    facade.CropBoxVisible = false;
                }
            }
            catch { }
        }

        private static List<ElementId> FindTerraceHighlightIds(Document doc)
        {
            List<ElementId> ids = [];
            foreach (Element el in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType())
            {
                string name = el.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? el.Name ?? string.Empty;
                if (name.Contains("террас", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("крыш", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("кровл", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("terrace", StringComparison.OrdinalIgnoreCase))
                {
                    ids.Add(el.Id);
                    if (ids.Count >= 5) break;
                }
            }
            return ids;
        }

        private static void ShowFinalReportDialog(
            UIDocument uidoc,
            Document doc,
            FacadesBatchResult res,
            FacadesSettings settings)
        {
            StringBuilder sb = new StringBuilder();

            sb.AppendLine($"Создано новых видов: {res.CreatedViewsCount}  |  Обновлено существующих: {res.UpdatedViewsCount}  |  Листов А3: {res.SheetsCreatedOrUpdated}");
            sb.AppendLine($"Режим графики: {(settings.GraphicsMode == FacadeGraphicsMode.Colored ? "Цветной (Consistent Colors + RAL)" : "Чертёж (Hidden Line)")}  |  Время: {res.ElapsedSeconds:0.0} с");
            if (res.FinishScheduleCreatedOrUpdated)
            {
                sb.AppendLine($"Ведомость отделки: «{settings.FinishScheduleName}» (размещена на первом листе фасадов)");
            }
            sb.AppendLine();
            sb.AppendLine("ФАСАДЫ:");

            int totalTagged = 0;
            int totalGeneratedMarks = 0;
            int totalMatCallouts = 0;

            foreach (FacadeItemReport f in res.Facades)
            {
                if (!f.Succeeded)
                {
                    sb.AppendLine($"• [ОШИБКА] {f.ViewName}: {f.ErrorMessage}");
                    continue;
                }

                totalTagged += f.OpeningsTagged;
                totalGeneratedMarks += f.OpeningMarksGenerated;
                totalMatCallouts += f.MaterialCalloutsAdded;

                string status = f.WasCreatedNew ? "создан" : "обновлён";
                string sheetPart = string.IsNullOrWhiteSpace(f.SheetNumber) ? "без листа" : $"лист {f.SheetNumber}";
                sb.AppendLine($"• {f.ViewName} ({status}, {sheetPart}) — М 1:{f.ChosenScale} ({f.ScaleNote})");
                sb.AppendLine($"    Оси: {f.AxesShown} (разм. {f.AxisDimensionsAdded}), отметки: {f.ElevationMarksAdded}, проёмы с марками: {f.OpeningsTagged} (нов. марок: {f.OpeningMarksGenerated}, разм.: {f.OpeningDimensionsAdded}), выноски мат.: {f.MaterialCalloutsAdded}, эл-ты фасада: {f.FacadeElementLabelsAdded}");
            }

            sb.AppendLine();
            sb.AppendLine($"Итого: проёмов с марками — {totalTagged} (сгенерировано и записано в модель: {totalGeneratedMarks}), выносок материалов — {totalMatCallouts}.");

            if (res.CreatedSystemTypes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("СОЗДАННЫЕ СИСТЕМНЫЕ ТИПЫ И СЕМЕЙСТВА:");
                foreach (string s in res.CreatedSystemTypes.Take(8))
                {
                    sb.AppendLine($"• {s}");
                }
            }

            if (res.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"ПРЕДУПРЕЖДЕНИЯ ({res.Warnings.Count}):");
                foreach (FacadeIssue w in res.Warnings.Take(12))
                {
                    string idsPart = w.ElementIds.Count > 0
                        ? $" [ID: {string.Join(", ", w.ElementIds.Select(id => id.Value))}]"
                        : string.Empty;
                    sb.AppendLine($"• [{w.Category}] {w.Description}{idsPart}");
                }
                if (res.Warnings.Count > 12)
                {
                    sb.AppendLine($"• ... и ещё {res.Warnings.Count - 12} (полный список в логе).");
                }
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine("Предупреждений нет — все проверки пройдены чисто.");
            }

            sb.AppendLine();
            sb.AppendLine($"Лог-файл: {res.LogFilePath}");

            TaskDialog dlg = new TaskDialog("Отчёт — Фасады по ГОСТ 21.501")
            {
                MainInstruction = res.Facades.Any(f => !f.Succeeded)
                    ? "Фасады оформлены с замечаниями (см. отчёт и лог)"
                    : "Четыре фасада по ГОСТ 21.501 успешно оформлены!",
                MainContent = sb.ToString(),
                CommonButtons = TaskDialogCommonButtons.Close,
                MainIcon = res.Warnings.Count > 0 ? TaskDialogIcon.TaskDialogIconWarning : TaskDialogIcon.TaskDialogIconInformation
            };

            if (res.ProblemElementIds.Count > 0)
            {
                dlg.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    $"Показать в модели ({res.ProblemElementIds.Count} проблемных элементов)",
                    "Выделит элементы из предупреждений (нет RAL, перекрытия, терраса) и приблизит их на виде.");
            }

            FacadeItemReport? firstOk = res.Facades.FirstOrDefault(f => f.Succeeded && f.ViewId != ElementId.InvalidElementId);
            if (firstOk != null)
            {
                dlg.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink2,
                    $"Открыть вид «{firstOk.ViewName}»",
                    "Переключится на первый оформленный фасад для визуальной проверки.");
            }

            TaskDialogResult r = dlg.Show();
            if (r == TaskDialogResult.CommandLink1 && res.ProblemElementIds.Count > 0)
            {
                try
                {
                    List<ElementId> validIds = res.ProblemElementIds.Where(id => doc.GetElement(id) != null).ToList();
                    if (validIds.Count > 0)
                    {
                        uidoc.Selection.SetElementIds(validIds);
                        uidoc.ShowElements(validIds);
                    }
                }
                catch { }
            }
            else if (r == TaskDialogResult.CommandLink2 && firstOk != null)
            {
                try
                {
                    if (doc.GetElement(firstOk.ViewId) is View targetView)
                    {
                        uidoc.ActiveView = targetView;
                    }
                }
                catch { }
            }
        }

        private static string ResolveLogFilePath()
        {
            try
            {
                string? dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrWhiteSpace(dir))
                    return Path.Combine(dir, "Facades.log");
            }
            catch { }
            return Path.Combine(Path.GetTempPath(), "Facades.log");
        }

        private static void WriteLogSafe(string path, List<string> lines)
        {
            try
            {
                File.WriteAllLines(path, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            catch { }
        }
    }
}

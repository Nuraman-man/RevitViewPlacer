using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitViewPlacer
{
    /// <summary>
    /// Команда Revit «Ригели по колоннам»: находит колонны в модели, подбирает ортогональные пролёты
    /// и создаёт ригели выбранного типа с соединением геометрии в одной операции отмены (TransactionGroup).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class ColumnBeamsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument? uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Ригели по колоннам", "Нет открытого документа Revit.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            if (doc.IsFamilyDocument)
            {
                TaskDialog.Show("Ригели по колоннам", "Команда предназначена для файла проекта (.rvt), а не редактора семейств.");
                return Result.Cancelled;
            }

            try
            {
                // 1. Собираем доступные типы балок (OST_StructuralFraming); если не загружены — автозагружаем из библиотеки Revit!
                List<BeamTypeOption> beamTypes = ColumnBeamsEngine.CollectBeamTypes(doc);
                if (beamTypes.Count == 0 && ColumnBeamsEngine.TryAutoLoadDefaultBeamFamily(doc, out _))
                {
                    beamTypes = ColumnBeamsEngine.CollectBeamTypes(doc);
                }

                if (beamTypes.Count == 0)
                {
                    TaskDialog.Show(
                        "Ригели по колоннам",
                        "В проекте не загружено ни одного семейства категории «Каркас несущий» (OST_StructuralFraming).\n" +
                        "Загрузите семейство балки/ригеля и повторите запуск команды.");
                    return Result.Cancelled;
                }

                // 2. Загружаем сохранённые настройки и проверяем текущее выделение колонн
                ColumnBeamsSettings settings = ColumnBeamsSettings.Load();
                ICollection<ElementId> selectedIds = uidoc.Selection.GetElementIds();
                (int selectedStructCols, int selectedArchCols) = CountSelectedColumns(doc, selectedIds);

                // 3. Показываем WPF-окно выбора типа балки и параметров
                ColumnBeamsWindow window = new ColumnBeamsWindow(
                    doc,
                    beamTypes,
                    settings,
                    selectedStructCols,
                    selectedArchCols,
                    doc.ActiveView?.Name);
                new WindowInteropHelper(window).Owner = uiapp.MainWindowHandle;
                window.ShowDialog();

                if (window.IsDeleteAllRequested)
                {
                    int deletedCount;
                    using (Transaction txDel = new Transaction(doc, "Удаление всех ригелей в проекте"))
                    {
                        SheetLayoutEngine.ConfigureSilentTransaction(txDel);
                        txDel.Start();
                        deletedCount = ColumnBeamsEngine.DeleteAllBeams(
                            doc,
                            window.DeleteOnlyPluginBeams,
                            window.ResultSettings.BeamComment);
                        txDel.Commit();
                    }

                    string scopeLabel = window.DeleteOnlyPluginBeams
                        ? "созданных плагином ригелей"
                        : "всех ригелей и балок";
                    TaskDialog.Show(
                        "Ригели по колоннам — Удаление",
                        $"Удалено элементов ({scopeLabel}): {deletedCount} шт.");
                    return Result.Succeeded;
                }

                if (!window.IsConfirmed || window.SelectedBeamSymbolId == ElementId.InvalidElementId)
                {
                    return Result.Cancelled;
                }

                // 4. Запускаем расчёт и создание ригелей с окном прогресса
                ColumnBeamsProgressWindow? progressWin = null;
                ColumnBeamsResult result;
                try
                {
                    progressWin = new ColumnBeamsProgressWindow();
                    new WindowInteropHelper(progressWin).Owner = uiapp.MainWindowHandle;
                    progressWin.Show();
                    progressWin.Report(0, 100, "Запуск поиска колонн...", forceRefresh: true);

                    result = ColumnBeamsEngine.Execute(
                        doc,
                        selectedIds,
                        doc.ActiveView,
                        window.SelectedBeamSymbolId,
                        window.ResultSettings,
                        (cur, tot, status) => progressWin.Report(cur, tot, status),
                        () => progressWin.IsCancellationRequested);
                }
                finally
                {
                    if (progressWin != null)
                    {
                        try { progressWin.Close(); } catch { }
                    }
                }

                if (result.WasCancelled)
                {
                    TaskDialog.Show(
                        "Ригели по колоннам",
                        "Операция отменена пользователем. Все изменения полностью отменены.");
                    return Result.Cancelled;
                }

                // 5. Итоговый отчёт пользователю с кнопкой «Показать в модели»
                ShowReportDialog(uidoc, result, window.ResultSettings);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog errDialog = new TaskDialog("Ригели по колоннам — ошибка")
                {
                    MainInstruction = "Не удалось выполнить расстановку ригелей.",
                    MainContent = ex.Message,
                    ExpandedContent = ex.ToString(),
                    CommonButtons = TaskDialogCommonButtons.Close
                };
                errDialog.Show();
                return Result.Failed;
            }
        }

        private static (int StructuralCount, int ArchitecturalCount) CountSelectedColumns(
            Document doc,
            ICollection<ElementId> selectedIds)
        {
            if (selectedIds == null || selectedIds.Count == 0) return (0, 0);

            int structCount = 0;
            int archCount = 0;
            foreach (ElementId id in selectedIds)
            {
                if (doc.GetElement(id) is FamilyInstance fi && fi.Category != null)
                {
                    long catVal = fi.Category.Id.Value;
                    if (catVal == (long)BuiltInCategory.OST_StructuralColumns)
                        structCount++;
                    else if (catVal == (long)BuiltInCategory.OST_Columns)
                        archCount++;
                }
            }
            return (structCount, archCount);
        }

        private static void ShowReportDialog(
            UIDocument uidoc,
            ColumnBeamsResult result,
            ColumnBeamsSettings settings)
        {
            StringBuilder content = new StringBuilder();
            string scopeDesc = result.UsedSelection
                ? "выделенные колонны"
                : (settings.SearchScope == ColumnSearchScope.ActiveView ? "активный вид" : "вся модель");

            content.AppendLine($"Область поиска: {scopeDesc}");
            content.AppendLine($"Найдено колонн всего: {result.ColumnsFoundTotal} (вертикальных в работе: {result.VerticalColumnsUsed})");
            if (result.OldBeamsDeletedCount > 0)
            {
                content.AppendLine($"Удалено старых авто-ригелей: {result.OldBeamsDeletedCount}");
            }
            content.AppendLine($"Создано новых ригелей: {result.BeamsCreatedCount}");
            content.AppendLine($"Пропущено дубликатов (ручных балок): {result.DuplicatesSkippedCount}");
            content.AppendLine($"Пропущено из-за пролёта (> {settings.MaxSpanMm:0} мм): {result.SpanExceededSkippedCount}");
            content.AppendLine($"Пропущено наклонных / некорректных колонн: {result.SlantedSkippedCount}");
            if (result.DifferentElevationPairsCount > 0)
            {
                content.AppendLine($"Пар с небольшим перепадом верха (выровнены горизонтально): {result.DifferentElevationPairsCount}");
            }
            content.AppendLine($"Ошибок соединения геометрии: {result.JoinErrorsCount}");
            if (result.CreationErrorsCount > 0)
            {
                content.AppendLine($"Ошибок создания балок: {result.CreationErrorsCount}");
            }
            content.AppendLine($"Время выполнения: {result.ElapsedSeconds:0.00} сек");

            if (result.DirectionSummaryLines.Count > 0)
            {
                content.AppendLine();
                content.AppendLine("Определённые направления по уровням:");
                foreach (string line in result.DirectionSummaryLines.Take(8))
                {
                    content.AppendLine("• " + line);
                }
                if (result.DirectionSummaryLines.Count > 8)
                {
                    content.AppendLine($"... и ещё {result.DirectionSummaryLines.Count - 8} ур.");
                }
            }

            if (result.Issues.Count > 0)
            {
                content.AppendLine();
                content.AppendLine($"Проблемные элементы и предупреждения ({result.Issues.Count}):");
                foreach (ColumnBeamIssue issue in result.Issues.Take(10))
                {
                    content.AppendLine($"• [{issue.Category}] {issue.Description}");
                }
                if (result.Issues.Count > 10)
                {
                    content.AppendLine($"... ещё {result.Issues.Count - 10} записей (см. «Подробнее» ниже).");
                }
            }

            StringBuilder expanded = new StringBuilder();
            if (result.Issues.Count > 0)
            {
                expanded.AppendLine("Полный список проблемных колонн и пар:");
                foreach (ColumnBeamIssue issue in result.Issues)
                {
                    expanded.AppendLine($"- [{issue.Category}] {issue.Description}");
                }
            }
            if (result.ProblemHostColumnIds.Count > 0)
            {
                expanded.AppendLine();
                expanded.AppendLine("ID проблемных колонн: " +
                    string.Join(", ", result.ProblemHostColumnIds.Select(id => id.Value)));
            }

            string mainInstruction = result.BeamsCreatedCount > 0
                ? $"Успешно создано ригелей: {result.BeamsCreatedCount}"
                : (result.ColumnsFoundTotal < 2
                    ? "Недостаточно вертикальных колонн для построения ригелей."
                    : "Новые ригели не созданы.");

            TaskDialog dialog = new TaskDialog("Ригели по колоннам — отчёт")
            {
                MainInstruction = mainInstruction,
                MainContent = content.ToString().TrimEnd(),
                ExpandedContent = expanded.ToString().TrimEnd(),
                CommonButtons = TaskDialogCommonButtons.Close
            };

            List<ElementId> problemIds = result.ProblemHostColumnIds.ToList();
            if (problemIds.Count > 0)
            {
                dialog.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    "Показать в модели",
                    $"Выделить проблемные колонны ({problemIds.Count} шт.) и приблизить на виде.");
            }

            if (result.CreatedBeamIds.Count > 0)
            {
                TaskDialogCommandLinkId createdLinkId = problemIds.Count > 0
                    ? TaskDialogCommandLinkId.CommandLink2
                    : TaskDialogCommandLinkId.CommandLink1;

                dialog.AddCommandLink(
                    createdLinkId,
                    "Выделить созданные ригели",
                    $"Выбрать все созданные ригели ({result.CreatedBeamIds.Count} шт.) в модели.");
            }

            TaskDialogResult dlgRes = dialog.Show();

            if (problemIds.Count > 0 && dlgRes == TaskDialogResult.CommandLink1)
            {
                try
                {
                    uidoc.Selection.SetElementIds(problemIds);
                    uidoc.ShowElements(problemIds);
                }
                catch { }
            }
            else if (result.CreatedBeamIds.Count > 0 &&
                ((problemIds.Count > 0 && dlgRes == TaskDialogResult.CommandLink2) ||
                 (problemIds.Count == 0 && dlgRes == TaskDialogResult.CommandLink1)))
            {
                try
                {
                    uidoc.Selection.SetElementIds(result.CreatedBeamIds);
                    uidoc.ShowElements(result.CreatedBeamIds);
                }
                catch { }
            }
        }
    }
}

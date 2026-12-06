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
    /// Команда Revit «Фундаменты по колоннам»:
    /// находит несущие колонны (OST_StructuralColumns) и строит под ними столбчатые (ФМ-1, ФМ-2...),
    /// ленточные или плитные фундаменты в одной операции отмены (TransactionGroup).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class ColumnFoundationsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument? uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Фундаменты по колоннам", "Нет открытого документа Revit.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            if (doc.IsFamilyDocument)
            {
                TaskDialog.Show("Фундаменты по колоннам", "Команда предназначена для файла проекта (.rvt), а не редактора семейств.");
                return Result.Cancelled;
            }

            try
            {
                ColumnFoundationsSettings settings = ColumnFoundationsSettings.Load();
                ICollection<ElementId> selectedIds = uidoc.Selection.GetElementIds();
                int selectedStructCols = CountSelectedStructuralColumns(doc, selectedIds);

                ColumnFoundationsWindow win = new ColumnFoundationsWindow(
                    doc, settings, selectedStructCols, doc.ActiveView?.Name);
                new WindowInteropHelper(win).Owner = uiapp.MainWindowHandle;
                win.ShowDialog();

                if (!win.IsConfirmed)
                {
                    return Result.Cancelled;
                }

                ColumnBeamsProgressWindow? progressWin = null;
                ColumnFoundationsResult result;
                try
                {
                    progressWin = new ColumnBeamsProgressWindow("Фундаменты по колоннам — выполнение");
                    new WindowInteropHelper(progressWin).Owner = uiapp.MainWindowHandle;
                    progressWin.Show();
                    progressWin.Report(0, 100, "Поиск несущих колонн...", forceRefresh: true);

                    result = ColumnFoundationsEngine.Execute(
                        doc,
                        selectedIds,
                        doc.ActiveView,
                        win.ResultSettings,
                        win.SelectedIsolatedSymbolId,
                        win.SelectedStripWallTypeId,
                        win.SelectedStripFamilySymbolId,
                        win.SelectedSlabTypeId,
                        win.SelectedLeanConcreteTypeId,
                        overlapResolver: (conflicts, suggestedMarginMm) =>
                        {
                            // Временно скрываем окно прогресса, пока пользователь выбирает вариант разрешения пересечений
                            try { progressWin.Hide(); } catch { }
                            var decision = AskUserOverlapResolution(conflicts, win.ResultSettings.IsolatedMarginMm, suggestedMarginMm);
                            try { if (decision.Action != OverlapResolutionAction.Cancel) progressWin.Show(); } catch { }
                            return decision;
                        },
                        reportProgress: (cur, tot, status) => progressWin.Report(cur, tot, status),
                        isCancellationRequested: () => progressWin.IsCancellationRequested);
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
                    TaskDialog.Show("Фундаменты по колоннам", "Операция отменена пользователем. Все изменения полностью отменены.");
                    return Result.Cancelled;
                }

                ShowReportDialog(uidoc, result);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog err = new TaskDialog("Фундаменты по колоннам — сообщение")
                {
                    MainInstruction = "Не удалось построить фундаменты.",
                    MainContent = ex.Message,
                    CommonButtons = TaskDialogCommonButtons.Close
                };
                err.Show();
                return Result.Failed;
            }
        }

        private static int CountSelectedStructuralColumns(Document doc, ICollection<ElementId> ids)
        {
            if (ids == null || ids.Count == 0) return 0;
            int cnt = 0;
            foreach (ElementId id in ids)
            {
                if (doc.GetElement(id) is FamilyInstance fi &&
                    fi.Category != null &&
                    fi.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns)
                {
                    cnt++;
                }
            }
            return cnt;
        }

        private static (OverlapResolutionAction Action, double SuggestedMarginMm) AskUserOverlapResolution(
            List<IsolatedOverlapConflict> conflicts,
            double currentMarginMm,
            double suggestedMarginMm)
        {
            StringBuilder info = new StringBuilder();
            info.AppendLine($"Обнаружено пересечений столбчатых фундаментов соседних колонн: {conflicts.Count}.");
            info.AppendLine();
            foreach (IsolatedOverlapConflict c in conflicts.Take(6))
            {
                info.AppendLine($"• Колонны [{c.ColA.ColumnId.Value} — {c.ColB.ColumnId.Value}]: шаг {c.CenterDistMm:0} мм, перекрытие ~{c.OverlapDepthMm:0} мм");
            }
            if (conflicts.Count > 6)
            {
                info.AppendLine($"... и ещё {conflicts.Count - 6} пар.");
            }

            TaskDialog dlg = new TaskDialog("Пересечение столбчатых фундаментов")
            {
                MainInstruction = "Подошвы соседних столбчатых фундаментов пересекаются. Выберите действие:",
                MainContent = info.ToString().TrimEnd(),
                CommonButtons = TaskDialogCommonButtons.Cancel
            };

            dlg.AddCommandLink(
                TaskDialogCommandLinkId.CommandLink1,
                "Оставить столбчатые и предупредить в отчёте (по умолчанию)",
                "Построить столбчатые фундаменты с текущим отступом и вывести ID пересекающихся колонн в отчёте.");

            dlg.AddCommandLink(
                TaskDialogCommandLinkId.CommandLink2,
                "Объединить в общую фундаментную плиту",
                "Переключиться на режим «Плита» по выпуклой оболочке колонн.");

            dlg.AddCommandLink(
                TaskDialogCommandLinkId.CommandLink3,
                $"Уменьшить отступ до {suggestedMarginMm:0} мм (было {currentMarginMm:0} мм)",
                "Пересчитать размеры подошв с уменьшенным отступом, чтобы избежать пересечений.");

            TaskDialogResult res = dlg.Show();
            return res switch
            {
                TaskDialogResult.CommandLink1 => (OverlapResolutionAction.KeepAndWarn, currentMarginMm),
                TaskDialogResult.CommandLink2 => (OverlapResolutionAction.MergeToSlab, currentMarginMm),
                TaskDialogResult.CommandLink3 => (OverlapResolutionAction.ReduceMargin, suggestedMarginMm),
                _ => (OverlapResolutionAction.Cancel, currentMarginMm)
            };
        }

        private static void ShowReportDialog(UIDocument uidoc, ColumnFoundationsResult res)
        {
            string modeLabel = res.EffectiveMode switch
            {
                FoundationMode.Isolated => "Столбчатые",
                FoundationMode.Strip => "Ленточные",
                FoundationMode.Slab => "Фундаментная плита",
                _ => res.EffectiveMode.ToString()
            };

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Режим: {modeLabel} (область: {(res.UsedSelection ? "выделение" : "вид / модель")})");
            sb.AppendLine($"Найдено несущих колонн: {res.ColumnsFoundTotal} (в работе: {res.ColumnsProcessed})");
            if (res.StackedUpperColumnsSkipped > 0)
                sb.AppendLine($"Пропущено верхних этажных колонн в стеках: {res.StackedUpperColumnsSkipped}");
            sb.AppendLine($"Создано фундаментов всего: {res.FoundationsCreatedCount}");

            if (res.CreatedByTypeName.Count > 0)
            {
                foreach (KeyValuePair<string, int> kv in res.CreatedByTypeName.OrderBy(k => k.Key))
                {
                    sb.AppendLine($"   • {kv.Key}: {kv.Value} шт.");
                }
            }

            if (res.LeanConcreteCreatedCount > 0)
                sb.AppendLine($"Создано элементов бетонной подготовки: {res.LeanConcreteCreatedCount}");
            if (res.ReplacedExistingCount > 0)
                sb.AppendLine($"Заменено существующих фундаментов: {res.ReplacedExistingCount}");
            sb.AppendLine($"Пропущено дубликатов: {res.DuplicatesSkippedCount}");
            sb.AppendLine($"Пропущено наклонных колонн: {res.SlantedSkippedCount}");
            sb.AppendLine($"Пересечений столбчатых фундаментов: {res.OverlapConflictsCount}");
            sb.AppendLine($"Ошибок соединения геометрии: {res.JoinErrorsCount}");
            if (res.CreationErrorsCount > 0)
                sb.AppendLine($"Ошибок создания: {res.CreationErrorsCount}");
            sb.AppendLine($"Время выполнения: {res.ElapsedSeconds:0.00} сек");

            if (res.Notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Примечания:");
                foreach (string n in res.Notes) sb.AppendLine(" • " + n);
            }

            if (res.Issues.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Предупреждения и проблемные колонны ({res.Issues.Count}):");
                foreach (FoundationIssue iss in res.Issues.Take(10))
                {
                    sb.AppendLine($" • [{iss.Category}] {iss.Description}");
                }
                if (res.Issues.Count > 10)
                    sb.AppendLine($" ... ещё {res.Issues.Count - 10} (см. «Подробнее»).");
            }

            StringBuilder exp = new StringBuilder();
            if (res.Issues.Count > 0)
            {
                exp.AppendLine("Полный список предупреждений и ошибок:");
                foreach (FoundationIssue iss in res.Issues)
                    exp.AppendLine($"- [{iss.Category}] {iss.Description}");
            }
            if (res.ProblemColumnIds.Count > 0)
            {
                exp.AppendLine();
                exp.AppendLine("ID проблемных колонн: " + string.Join(", ", res.ProblemColumnIds.Select(id => id.Value)));
            }

            TaskDialog dlg = new TaskDialog("Фундаменты по колоннам — отчёт")
            {
                MainInstruction = res.FoundationsCreatedCount > 0
                    ? $"Создано фундаментов: {res.FoundationsCreatedCount}"
                    : "Новые фундаменты не созданы.",
                MainContent = sb.ToString().TrimEnd(),
                ExpandedContent = exp.ToString().TrimEnd(),
                CommonButtons = TaskDialogCommonButtons.Close
            };

            List<ElementId> problemIds = res.ProblemColumnIds.ToList();
            if (problemIds.Count > 0)
            {
                dlg.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    "Показать в модели",
                    $"Выделить проблемные колонны ({problemIds.Count} шт.) и приблизить на виде.");
            }

            if (res.CreatedFoundationIds.Count > 0)
            {
                TaskDialogCommandLinkId linkId = problemIds.Count > 0
                    ? TaskDialogCommandLinkId.CommandLink2
                    : TaskDialogCommandLinkId.CommandLink1;
                dlg.AddCommandLink(
                    linkId,
                    "Выделить созданные фундаменты",
                    $"Выбрать все созданные фундаменты ({res.CreatedFoundationIds.Count} шт.) в модели.");
            }

            TaskDialogResult dlgRes = dlg.Show();
            if (problemIds.Count > 0 && dlgRes == TaskDialogResult.CommandLink1)
            {
                try
                {
                    uidoc.Selection.SetElementIds(problemIds);
                    uidoc.ShowElements(problemIds);
                }
                catch { }
            }
            else if (res.CreatedFoundationIds.Count > 0 &&
                ((problemIds.Count > 0 && dlgRes == TaskDialogResult.CommandLink2) ||
                 (problemIds.Count == 0 && dlgRes == TaskDialogResult.CommandLink1)))
            {
                try
                {
                    uidoc.Selection.SetElementIds(res.CreatedFoundationIds);
                    uidoc.ShowElements(res.CreatedFoundationIds);
                }
                catch { }
            }
        }
    }
}

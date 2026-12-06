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
    /// Команда Revit «Разрезы ГОСТ 21.501»:
    /// открывает окно настроек WPF и комплексно оформляет один или все разрезы модели по ГОСТ 21.501
    /// внутри единой TransactionGroup (Ctrl+Z откатывает всё целиком).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class FormatSectionsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            return ExecuteWithDialog(commandData.Application, preferActiveOnly: false, ref message);
        }

        internal static Result ExecuteWithDialog(UIApplication uiapp, bool preferActiveOnly, ref string message)
        {
            UIDocument? uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Разрезы ГОСТ 21.501", "Нет открытого документа Revit.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            if (doc.IsFamilyDocument)
            {
                TaskDialog.Show("Разрезы ГОСТ 21.501", "Команда предназначена для файла проекта (.rvt).");
                return Result.Cancelled;
            }

            try
            {
                List<ViewSection> allSections = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewSection))
                    .Cast<ViewSection>()
                    .Where(v => !v.IsTemplate && v.ViewType == ViewType.Section)
                    .OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                ViewSection? activeSection = doc.ActiveView is ViewSection vs && !vs.IsTemplate && vs.ViewType == ViewType.Section
                    ? vs
                    : null;

                SectionGostSettings settings = SectionGostSettings.Load();
                if (preferActiveOnly && activeSection != null)
                {
                    settings.TargetScope = SectionTargetScope.ActiveSectionOnly;
                }

                SectionGostWindow win = new SectionGostWindow(
                    doc,
                    settings,
                    hasActiveSection: activeSection != null,
                    activeSectionName: activeSection?.Name,
                    totalSectionsCount: allSections.Count);
                new WindowInteropHelper(win).Owner = uiapp.MainWindowHandle;
                win.ShowDialog();

                if (!win.IsConfirmed)
                {
                    return Result.Cancelled;
                }

                List<ElementId> targetIds = win.ResultSettings.TargetScope == SectionTargetScope.ActiveSectionOnly && activeSection != null
                    ? [activeSection.Id]
                    : allSections.Select(s => s.Id).ToList();

                SectionGostBatchResult result = SectionGostEngine.Execute(doc, targetIds, win.ResultSettings);
                ShowReportDialog(uidoc, result);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog err = new TaskDialog("Разрезы ГОСТ 21.501 — ошибка")
                {
                    MainInstruction = "Не удалось завершить оформление разрезов.",
                    MainContent = ex.Message,
                    ExpandedContent = ex.ToString(),
                    CommonButtons = TaskDialogCommonButtons.Close
                };
                err.Show();
                return Result.Failed;
            }
        }

        private static void ShowReportDialog(UIDocument uidoc, SectionGostBatchResult res)
        {
            int totalDims = res.Reports.Sum(r => r.DimensionsAdded);
            int totalDupDims = res.Reports.Sum(r => r.DimensionsSkippedDuplicate);
            int totalSpots = res.Reports.Sum(r => r.SpotElevationsAdded);
            int totalRoomTags = res.Reports.Sum(r => r.RoomTagsAdded + r.RoomNotesFallbackAdded);
            int totalCallouts = res.Reports.Sum(r => r.MultilayerCalloutsAdded);
            int totalColMarks = res.Reports.Sum(r => r.ColumnMarksAdded);
            int totalBeamMarks = res.Reports.Sum(r => r.BeamMarksAdded);
            int totalLevels = res.Reports.Sum(r => r.LevelsAdjusted);
            int totalGrids = res.Reports.Sum(r => r.GridsAdjusted);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Обработано разрезов успешно: {res.SectionsProcessed} из {res.Reports.Count}");
            if (res.SectionsAutoCreated > 0)
                sb.AppendLine($"Автоматически создано новых разрезов: {res.SectionsAutoCreated}");
            sb.AppendLine($"Добавлено нативных размеров: {totalDims} (пропущено дубликатов: {totalDupDims})");
            sb.AppendLine($"Добавлено отметок земли/фундамента: {totalSpots}");
            sb.AppendLine($"Добавлено подписей помещений: {totalRoomTags}");
            sb.AppendLine($"Добавлено многослойных выносок конструкций: {totalCallouts}");
            sb.AppendLine($"Добавлено марок ГОСТ 21.501: колонн (К) — {totalColMarks}, ригелей (Р) — {totalBeamMarks}");
            sb.AppendLine($"Настроено уровней (с разведением близких): {totalLevels}, осей: {totalGrids}");
            if (res.MaterialsPatchedCount > 0)
                sb.AppendLine($"Назначена штриховка сечения (Cut Pattern) материалам: {res.MaterialsPatchedCount}");
            if (res.PlansLinkedCount > 0)
                sb.AppendLine($"Проверена видимость линий разрезов на планах этажей: {res.PlansLinkedCount}");

            if (res.CreatedSystemTypes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Созданные типы и шаблоны:");
                foreach (string s in res.CreatedSystemTypes)
                    sb.AppendLine(" • " + s);
            }

            StringBuilder details = new StringBuilder();
            foreach (SectionItemReport item in res.Reports)
            {
                if (item.Succeeded)
                {
                    details.AppendLine(
                        $"[OK] ID {item.SectionId.Value} «{item.SectionName}»: размеры +{item.DimensionsAdded} (дублей {item.DimensionsSkippedDuplicate}), " +
                        $"отметки +{item.SpotElevationsAdded}, помещения +{item.RoomTagsAdded + item.RoomNotesFallbackAdded}, выноски +{item.MultilayerCalloutsAdded}, " +
                        $"колонны +{item.ColumnMarksAdded}, ригели +{item.BeamMarksAdded}" +
                        (item.CenteredOnSheet ? ", отцентрирован на листе" : ""));
                    foreach (string note in item.Notes)
                        details.AppendLine("    Примечание: " + note);
                }
                else
                {
                    details.AppendLine($"[ОШИБКА] ID {item.SectionId.Value} «{item.SectionName}»: {item.ErrorMessage}");
                }
            }

            if (res.ProblemSectionIds.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Проблемные разрезы ({res.ProblemSectionIds.Count}): ID " +
                    string.Join(", ", res.ProblemSectionIds.Select(id => id.Value)));
            }

            TaskDialog dialog = new TaskDialog("Разрезы ГОСТ 21.501 — отчёт")
            {
                MainInstruction = res.ProblemSectionIds.Count == 0
                    ? $"Оформление разрезов по ГОСТ 21.501 завершено ({res.SectionsProcessed} шт.)"
                    : $"Обработано {res.SectionsProcessed} из {res.Reports.Count} (есть ошибки: {res.ProblemSectionIds.Count})",
                MainContent = sb.ToString().TrimEnd(),
                ExpandedContent = details.ToString().TrimEnd(),
                CommonButtons = TaskDialogCommonButtons.Close
            };

            if (res.ProblemSectionIds.Count > 0)
            {
                dialog.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    "Открыть первый проблемный разрез",
                    $"Переключиться на вид ID {res.ProblemSectionIds[0].Value} для проверки.");
            }
            else if (res.Reports.Count > 0 && res.Reports[0].Succeeded)
            {
                dialog.AddCommandLink(
                    TaskDialogCommandLinkId.CommandLink1,
                    $"Открыть разрез «{res.Reports[0].SectionName}»",
                    "Перейти к оформленному разрезу для визуальной проверки.");
            }

            TaskDialogResult dlgRes = dialog.Show();
            if (dlgRes == TaskDialogResult.CommandLink1)
            {
                ElementId targetId = res.ProblemSectionIds.Count > 0
                    ? res.ProblemSectionIds[0]
                    : res.Reports[0].SectionId;

                if (uidoc.Document.GetElement(targetId) is View targetView)
                {
                    try { uidoc.ActiveView = targetView; } catch { }
                }
            }
        }
    }
}

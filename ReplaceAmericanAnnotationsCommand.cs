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
    /// Команда Revit «Стандарты ГОСТ (Аннотации)»:
    /// загружает российские семейства аннотаций из встроенной папки Annotations\ (184 .rfa)
    /// и заменяет американские системные обозначения, марки и размеры на российские ГОСТ в одной TransactionGroup.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class ReplaceAmericanAnnotationsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument? uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Стандарты ГОСТ (Аннотации)", "Нет открытого документа Revit.");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            if (doc.IsFamilyDocument)
            {
                TaskDialog.Show("Стандарты ГОСТ (Аннотации)", "Команда предназначена для файла проекта (.rvt).");
                return Result.Cancelled;
            }

            try
            {
                string? rootDir = GostAnnotationsManager.ResolveAnnotationsRootDir();
                if (string.IsNullOrWhiteSpace(rootDir))
                {
                    TaskDialog.Show(
                        "Стандарты ГОСТ (Аннотации)",
                        "Не найдена папка Annotations\\ со встроенными российскими семействами аннотаций (.rfa).");
                    return Result.Failed;
                }

                List<GostAnnotationsFolderInfo> folders = GostAnnotationsManager.GetLibraryFolderSummary(rootDir);
                int totalRfas = folders.Sum(f => f.FileCount);

                GostAnnotationsWindow win = new GostAnnotationsWindow(folders, totalRfas);
                new WindowInteropHelper(win).Owner = uiapp.MainWindowHandle;
                win.ShowDialog();

                if (!win.IsConfirmed)
                {
                    return Result.Cancelled;
                }

                ColumnBeamsProgressWindow? progressWin = null;
                GostAnnotationsResult result;
                try
                {
                    progressWin = new ColumnBeamsProgressWindow("Стандарты ГОСТ — замена аннотаций");
                    new WindowInteropHelper(progressWin).Owner = uiapp.MainWindowHandle;
                    progressWin.Show();
                    progressWin.Report(0, 100, "Запуск замены стандартов на ГОСТ...", forceRefresh: true);

                    result = GostAnnotationsManager.ApplyRussianGostStandards(
                        doc,
                        win.ResultOptions,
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
                    TaskDialog.Show("Стандарты ГОСТ (Аннотации)", "Операция отменена пользователем. Все изменения откатились.");
                    return Result.Cancelled;
                }

                ShowReport(result);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog err = new TaskDialog("Стандарты ГОСТ (Аннотации) — ошибка")
                {
                    MainInstruction = "Не удалось завершить замену стандартов аннотаций.",
                    MainContent = ex.Message,
                    ExpandedContent = ex.ToString(),
                    CommonButtons = TaskDialogCommonButtons.Close
                };
                err.Show();
                return Result.Failed;
            }
        }

        private static void ShowReport(GostAnnotationsResult res)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Загружено новых российских семейств (.rfa): {res.FamiliesLoadedCount} (уже было в проекте: {res.FamiliesAlreadyPresentCount})");
            sb.AppendLine($"Обновлено типов уровней: {res.LevelTypesUpdated}, осей: {res.GridTypesUpdated}");
            sb.AppendLine($"Обновлено обозначений разрезов: {res.SectionTagsUpdated}, фрагментов: {res.CalloutTagsUpdated}");
            sb.AppendLine($"Обновлено высотных отметок: {res.SpotElevationTypesUpdated}, фасадов: {res.ElevationTagsUpdated}, заголовков видов: {res.ViewportTypesUpdated}");
            sb.AppendLine($"Назначено русских марок по умолчанию (TG): {res.DefaultTagCategoriesSet} кат.");
            sb.AppendLine($"Заменено размещённых американских марок на видах: {res.PlacedTagsReplaced}");
            if (res.DimensionTypesUpdated > 0)
            {
                sb.AppendLine($"Переведено размерных стилей на ГОСТ (мм / 45°): {res.DimensionTypesUpdated}");
            }
            sb.AppendLine($"Время выполнения: {res.ElapsedSeconds:0.00} сек");

            if (res.Details.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Применённые стандарты ГОСТ:");
                foreach (string d in res.Details)
                    sb.AppendLine(" • " + d);
            }

            string expanded = res.Errors.Count > 0
                ? "Пропущенные файлы / замечания:\n- " + string.Join("\n- ", res.Errors.Take(30))
                : string.Empty;

            TaskDialog dlg = new TaskDialog("Стандарты ГОСТ (Аннотации) — готово")
            {
                MainInstruction = "Российские стандарты аннотаций ГОСТ применены к проекту",
                MainContent = sb.ToString().TrimEnd(),
                ExpandedContent = expanded,
                CommonButtons = TaskDialogCommonButtons.Close
            };
            dlg.Show();
        }
    }
}

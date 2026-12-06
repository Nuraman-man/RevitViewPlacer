using System;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitViewPlacer
{
    /// <summary>
    /// Команда Revit для автоматической расстановки комплектов мебели по названиям помещений из библиотек .rfa.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class AutoFurnishCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument uidoc = uiapp.ActiveUIDocument;
            if (uidoc == null)
            {
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;

            AutoFurnishWindow window = new AutoFurnishWindow(doc);
            new WindowInteropHelper(window).Owner = uiapp.MainWindowHandle;
            window.ShowDialog();

            if (window.IsDeleteAllRequested)
            {
                int deletedCount;
                using (Transaction txDel = new Transaction(doc, "Удаление всей мебели в проекте"))
                {
                    SheetLayoutEngine.ConfigureSilentTransaction(txDel);
                    txDel.Start();
                    deletedCount = AutoFurnishEngine.DeleteAllFurniture(doc, window.DeleteOnlyPluginFurniture);
                    txDel.Commit();
                }

                string scopeLabel = window.DeleteOnlyPluginFurniture
                    ? "расставленной плагином мебели"
                    : "всей мебели и сантехники";
                TaskDialog.Show(
                    "Авторасстановка мебели — Удаление",
                    $"Удалено элементов ({scopeLabel}): {deletedCount} шт.");
                return Result.Succeeded;
            }

            if (!window.IsConfirmed)
            {
                return Result.Cancelled;
            }

            AutoFurnishResult result;
            using (Transaction tx = new Transaction(doc, "Авторасстановка мебели по названиям помещений"))
            {
                SheetLayoutEngine.ConfigureSilentTransaction(tx);
                tx.Start();

                result = AutoFurnishEngine.ExecuteFurnishing(
                    doc,
                    window.ResultPlanItems,
                    window.ResultConfig,
                    window.DeletePreviousPluginFurniture,
                    window.FixRoomSpelling,
                    window.SelectedLevelIds);

                tx.Commit();
            }

            string levelsInfo = window.SelectedLevelNames.Count > 0
                ? string.Join(", ", window.SelectedLevelNames)
                : "все выбранные";

            string summary =
                $"Этажи расстановки: {levelsInfo}\n" +
                $"Размещено элементов мебели и оборудования: {result.PlacedCount}\n" +
                $"Меблировано помещений: {result.RoomsFurnishedCount}\n" +
                $"Удалено старой автомебели (на выбранных этажах): {result.DeletedPreviousCount}\n" +
                $"Исправлено названий помещений: {result.SpellFixedCount}";

            if (result.SpellFixes.Count > 0)
            {
                var topFixes = result.SpellFixes
                    .Take(10)
                    .Select(f => $"№{f.RoomNumber}: «{f.OldName}» → «{f.NewName}»")
                    .ToList();
                summary += "\n\nИсправленные опечатки:\n• " + string.Join("\n• ", topFixes);
                if (result.SpellFixes.Count > 10)
                {
                    summary += $"\n... и ещё {result.SpellFixes.Count - 10} исправл.";
                }
            }

            if (result.FurnishedRoomSummaries.Count > 0)
            {
                var topRooms = result.FurnishedRoomSummaries.Take(15).ToList();
                summary += "\n\nПо помещениям:\n• " + string.Join("\n• ", topRooms);
                if (result.FurnishedRoomSummaries.Count > 15)
                {
                    summary += $"\n... и ещё {result.FurnishedRoomSummaries.Count - 15} помещ.";
                }
            }

            if (result.Warnings.Count > 0)
            {
                summary += "\n\nПримечания:\n- " + string.Join("\n- ", result.Warnings.Take(8));
            }

            TaskDialog dialog = new TaskDialog("Авторасстановка мебели по названиям")
            {
                MainInstruction = result.PlacedCount > 0
                    ? "Мебель успешно расставлена по названиям помещений!"
                    : "Новые экземпляры не размещены.",
                MainContent = summary,
                CommonButtons = TaskDialogCommonButtons.Ok
            };
            dialog.Show();

            return Result.Succeeded;
        }
    }
}

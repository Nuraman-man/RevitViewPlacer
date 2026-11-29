using System;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitViewPlacer
{
    /// <summary>
    /// Команда Revit для автоматической расстановки мебели по помещениям из библиотек .rfa.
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

            if (!window.IsConfirmed)
            {
                return Result.Cancelled;
            }

            AutoFurnishResult result;
            using (Transaction tx = new Transaction(doc, "Авторасстановка мебели по помещениям"))
            {
                SheetLayoutEngine.ConfigureSilentTransaction(tx);
                tx.Start();

                result = AutoFurnishEngine.ExecuteFurnishing(
                    doc,
                    window.ResultPlanItems,
                    window.ResultConfig,
                    window.DeletePreviousPluginFurniture);

                tx.Commit();
            }

            string summary =
                $"Размещено экземпляров мебели: {result.PlacedCount}\n" +
                $"Обработано помещений: {result.RoomsFurnishedCount}\n" +
                $"Удалено старой автомебели: {result.DeletedPreviousCount}";

            if (result.Warnings.Count > 0)
            {
                summary += "\n\nПредупреждения:\n- " + string.Join("\n- ", result.Warnings);
            }

            TaskDialog dialog = new TaskDialog("Авторасстановка мебели")
            {
                MainInstruction = result.PlacedCount > 0
                    ? "Мебель успешно расставлена!"
                    : "Новые экземпляры не размещены.",
                MainContent = summary,
                CommonButtons = TaskDialogCommonButtons.Ok
            };
            dialog.Show();

            return Result.Succeeded;
        }
    }
}

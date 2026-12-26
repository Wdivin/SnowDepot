namespace SnowDepot.App;

/// <summary>Перенос первого профиля из ветки main в свою: объяснение и само действие.</summary>
static class SeparateDialog
{
    /// <returns>null — игрок отказался, иначе удался ли перенос.</returns>
    public static async Task<bool?> Run(AppHost host)
    {
        if (host.Busy || AppDialog.Ask(host.Window, "Перенести сейвы в отдельную ветку?",
                "Первый профиль перейдёт из ветки main в свою вместе с историей, копиями и отложенными вариантами. " +
                "Сейвы не изменятся. В main останется описание репозитория.\n\n" +
                "Сначала обнови и закрой SnowDepot на остальных компьютерах. Версия 1.1.0 и скрипт Snowrunner-Starter " +
                "после переноса не смогут запустить игру, а сыгранное через них в это время может не попасть на сервер.\n\n" +
                "Вернуть прежнее устройство кнопкой нельзя.", null, "Перенести", "Отмена") != 0) return null;
        var launcher = new Launcher(host.Paths, host.Ui);
        if (await host.Run(launcher.Separate) == LauncherResult.Success) return true;
        AppDialog.Tell(host.Window, "Перенос не выполнен", (launcher.LastError ?? "Подробности в журнале.") + "\n\nСейвы не изменены.");
        return false;
    }
}

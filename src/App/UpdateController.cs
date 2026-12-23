using System.IO;

namespace SnowDepot.App;

enum UpdateState { Idle, Checking, Available, Downloading, Ready, Failed }

/// <summary>Фоновая проверка и загрузка обновлений. Перед игрой загрузка останавливается.</summary>
sealed class UpdateController(UpdateService? service)
{
    CancellationTokenSource? running;
    AvailableUpdate? found;

    public event Action? Changed;
    public UpdateState State { get; private set; }
    public string Text { get; private set; } = "";
    public bool Supported => service is not null;
    public string? Version => found?.Display;
    public DownloadProgress Progress { get; private set; }

    /// <summary>Причина последней неудачи.</summary>
    public string? Problem { get; private set; }

    /// <summary>Из папки разработки обновлять нечего: рядом с программой лежат её отдельные библиотеки.</summary>
    internal static bool IsDevelopment => File.Exists(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "SnowDepot.dll"));

    public static UpdateController Create(AppPaths paths)
    {
        var exe = Environment.ProcessPath!;
        if (IsDevelopment) return new(null);
        var service = new UpdateService(paths, exe, App.CurrentVersion, UpdateTransfer.CreateDefault());
        service.CleanUp();
        return new(service);
    }

    public async Task Check(UpdateChannel channel, bool download)
    {
        if (service is null || State is UpdateState.Checking or UpdateState.Downloading) return;
        var source = running = new CancellationTokenSource();
        try
        {
            found = null;
            Set(UpdateState.Checking, "Проверяю обновления…");
            found = await Task.Run(() => service.Find(channel, source.Token));
            if (found is null)
            {
                Set(UpdateState.Idle, "Установлена последняя версия.");
                return;
            }
            Set(service.Ready == found ? UpdateState.Ready : UpdateState.Available, $"Доступна версия {found.Display}.");
        }
        catch (OperationCanceledException)
        {
            Set(UpdateState.Idle, "Проверка отменена.");
            return;
        }
        catch (Exception ex)
        {
            Problem = ex.Message;
            Set(UpdateState.Failed, $"Не удалось проверить обновления: {ex.Message}");
            return;
        }
        finally { Release(source); }
        if (download && State == UpdateState.Available) await Download();
    }

    public async Task Download()
    {
        if (service is null || found is null || State is UpdateState.Checking or UpdateState.Downloading) return;
        var source = running = new CancellationTokenSource();
        try
        {
            Progress = default;
            Set(UpdateState.Downloading, "Загрузка…");
            var progress = new Progress<DownloadProgress>(x =>
            {
                if (State != UpdateState.Downloading) return;
                Progress = x;
                Set(State, $"Загрузка {x.Amount}");
            });
            await Task.Run(() => service.Download(found, progress, source.Token));
            Set(UpdateState.Ready, $"Версия {found.Display} готова к установке.");
        }
        catch (OperationCanceledException)
        {
            Set(UpdateState.Available, $"Загрузка остановлена. Доступна версия {found.Display}.");
        }
        catch (Exception ex)
        {
            Problem = ex.Message;
            Set(UpdateState.Failed, $"Не удалось скачать обновление: {ex.Message}");
        }
        finally { Release(source); }
    }

    public void Cancel() => running?.Cancel();

    /// <summary>Запускает установку готового обновления. Вызывать непосредственно перед выходом.</summary>
    public bool Install(bool restart) => State == UpdateState.Ready && service!.StartInstaller(restart);

    void Release(CancellationTokenSource source)
    {
        if (running == source) running = null;
        source.Dispose();
    }

    void Set(UpdateState state, string text)
    {
        State = state;
        Text = text;
        Changed?.Invoke();
    }
}

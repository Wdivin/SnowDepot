// Ведёт себя как игра: меняет, добавляет и удаляет сохранения. Управляется файлами в папке PUBLIC.
var root = Environment.GetEnvironmentVariable("PUBLIC")!;
var custom = Path.Combine(root, "saves-path.txt");
var saves = File.Exists(custom)
    ? File.ReadAllText(custom).Trim()
    : Path.Combine(root, "Documents", "Steam", "RUNE", "1465360", "remote");

var save = Path.Combine(saves, "save.cfg");
// В новом профиле сохранений ещё нет.
var before = File.Exists(save) ? int.Parse(File.ReadAllText(save).Trim()) : 0;
File.WriteAllText(save, (before + 1).ToString());
File.WriteAllText(Path.Combine(saves, "added.cfg"), "created-by-game");
File.Delete(Path.Combine(saves, "delete.cfg"));
if (args.Length > 0) File.WriteAllText(Path.Combine(saves, "arguments.cfg"), string.Join('|', args));

var disconnect = Path.Combine(root, "disconnect.txt");
if (File.Exists(disconnect))
{
    var remote = File.ReadAllText(disconnect).Trim();
    File.Delete(disconnect);
    Directory.Move(remote, remote + ".offline");
}

// Пока файл существует, игра «работает». Предел не даёт процессу остаться после сбоя теста.
var hold = Path.Combine(root, "hold.txt");
for (var i = 0; i < 600 && File.Exists(hold); i++) Thread.Sleep(50);

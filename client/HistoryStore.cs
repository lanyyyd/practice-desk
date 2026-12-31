using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Desk;

// Keep the most recent conversations for this Windows user, server and login.
// Writes are serialized off the UI thread so a late save cannot undo a clear.
internal sealed class HistoryStore : INotifyPropertyChanged
{
    readonly byte[] scope;
    readonly string path;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    Task lastWrite = Task.CompletedTask;
    public AnswerHistory History { get; }
    public string Warning { get; private set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;

    public HistoryStore(Uri server, string account, string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PracticeDesk", "history");
        scope = SHA256.HashData(Encoding.UTF8.GetBytes(server.AbsoluteUri + "\n" + account));
        path = Path.Combine(directory, Convert.ToHexString(scope) + ".bin");
        try
        {
            if (File.Exists(path))
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), scope, DataProtectionScope.CurrentUser);
                History = new AnswerHistory(JsonSerializer.Deserialize<HistoryTurn[]>(bytes));
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
        {
            Warning = "无法读取此账号以前的本机记录。";
        }
        History ??= new AnswerHistory();
        History.Changed += Save;
    }

    void Save()
    {
        var turns = History.Snapshot();
        lastWrite = lastWrite.ContinueWith(_ =>
        {
            string warning = "";
            try
            {
                if (turns.Length == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else
                {
                    byte[] data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(turns),
                        scope, DataProtectionScope.CurrentUser);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(temp, data);
                        File.Move(temp, path, true);
                    }
                    finally { File.Delete(temp); }
                }
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
            {
                warning = turns.Length == 0 ? "本机记录删除失败，请检查文件权限。" : "本机记录保存失败，当前仍可查看。";
            }
            if (!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(() =>
                {
                    if (warning == Warning) return;
                    Warning = warning;
                    PropertyChanged?.Invoke(this, new(nameof(Warning)));
                });
        }, TaskScheduler.Default);
    }

    public void Flush()
    {
        History.Changed -= Save;
        lastWrite.GetAwaiter().GetResult();
    }
}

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
    readonly string path, chatPath;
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
        string key = Convert.ToHexString(scope);
        path = Path.Combine(directory, key + ".bin");
        chatPath = Path.Combine(directory, key + ".chat.bin");
        HistoryTurn[]? turns = null;
        ChatTurn[]? chats = null;
        try
        {
            if (File.Exists(path))
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), scope, DataProtectionScope.CurrentUser);
                turns = JsonSerializer.Deserialize<HistoryTurn[]>(bytes);
            }
            if (File.Exists(chatPath))
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(chatPath), scope, DataProtectionScope.CurrentUser);
                chats = JsonSerializer.Deserialize<ChatTurn[]>(bytes);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
        {
            Warning = "无法读取此账号以前的本机记录。";
        }
        History = new AnswerHistory(turns, chats);
        History.Changed += Save;
    }

    void Write<T>(string file, T[] items)
    {
        if (items.Length == 0)
        {
            if (File.Exists(file)) File.Delete(file);
            return;
        }
        byte[] data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(items),
            scope, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, file, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    void Save()
    {
        var turns = History.Snapshot();
        var chats = History.SnapshotChats();
        lastWrite = lastWrite.ContinueWith(_ =>
        {
            string warning = "";
            try
            {
                Write(path, turns);
                Write(chatPath, chats);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
            {
                warning = turns.Length == 0 && chats.Length == 0
                    ? "本机记录删除失败，请检查文件权限。" : "本机记录保存失败，当前仍可查看。";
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

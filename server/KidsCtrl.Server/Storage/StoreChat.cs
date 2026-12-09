using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;

namespace KidsCtrl.Server.Storage;

/// <summary>Who a chat page is signed in as.</summary>
public sealed record ChatAccount(string DeviceId, string UserSid, string? UserName);

/// <summary>
/// <see cref="Hidden"/>: when the child removed it (parents still see it). <see cref="Program"/>: null when it has none.
/// </summary>
public sealed record ChatRow(string Id, string DeviceId, string UserSid, string? UserName, string Title, DateTimeOffset Created,
    DateTimeOffset Updated, DateTimeOffset? Hidden, string? Program = null);

/// <summary>
/// Role is user or assistant. <see cref="Images"/>: picture IDs. <see cref="Kind"/> "help": the child pressed Help!.
/// <see cref="Code"/>: the program sent with the child's message, or the one the AI put in the editor.
/// <see cref="Output"/>: the last Run's output sent with the child's message.
/// </summary>
public sealed record ChatMessageRow(long Id, string Role, string Text, string? Model, DateTimeOffset At, List<ChatImageInfo> Images,
    string? Kind = null, string? Code = null, string? Output = null);

/// <summary>The Code Lab's part of one exchange. AiProgram: the program the AI put in the editor, or null.</summary>
public sealed record NewChatLab(string? Kind, string Program, string? Output, string? AiProgram);

public sealed record ChatImageInfo(string Id, string? Prompt);

/// <summary>Stored with its answer.</summary>
public sealed record NewChatImage(string Mime, string? Prompt, byte[] Data);

public sealed partial class Store
{
    // ------------------------------------------------------------------ AI chat

    public void AddChatCode(string codeHash, ChatAccount who, DateTimeOffset expires, Tx? tx = null) => With(tx, t => t.Exec(
        "INSERT INTO chat_codes (code_hash, device_id, user_sid, user_name, expires) VALUES ($h, $d, $s, $n, $e)",
        ("$h", codeHash), ("$d", who.DeviceId), ("$s", who.UserSid), ("$n", who.UserName), ("$e", Ts(expires))));

    /// <summary>A code works once. Null when it is unknown or expired.</summary>
    public ChatAccount? TakeChatCode(string codeHash, DateTimeOffset now) => With(null, t =>
    {
        var who = t.Query("SELECT * FROM chat_codes WHERE code_hash = $h AND expires > $now",
            r => new ChatAccount((string)r["device_id"], (string)r["user_sid"], Str(r, "user_name")), ("$h", codeHash), ("$now", Ts(now))).FirstOrDefault();
        t.Exec("DELETE FROM chat_codes WHERE code_hash = $h OR expires <= $now", ("$h", codeHash), ("$now", Ts(now)));
        return who;
    });

    static ChatRow MapChat(SqliteDataReader r) => new((string)r["id"], (string)r["device_id"], (string)r["user_sid"], Str(r, "user_name"),
        (string)r["title"], ParseTs((string)r["created"]), ParseTs((string)r["updated"]), ParseTsOrNull(r, "hidden"), Str(r, "program"));

    /// <summary>Newest first, without removed ones unless <paramref name="withHidden"/>.</summary>
    public List<ChatRow> ListChats(string deviceId, string userSid, bool withHidden = false) => With(null, t => t.Query(
        "SELECT * FROM chats WHERE device_id = $d AND user_sid = $s" + (withHidden ? "" : " AND hidden IS NULL") + " ORDER BY updated DESC",
        MapChat, ("$d", deviceId), ("$s", userSid)));

    /// <summary>The parents' list, newest first.</summary>
    public List<ChatRow> ListAllChats(int limit) => With(null, t => t.Query("SELECT * FROM chats ORDER BY updated DESC LIMIT $n", MapChat, ("$n", limit)));

    public ChatRow? GetChat(string id, Tx? tx = null) => With(tx, t => t.Query("SELECT * FROM chats WHERE id = $id", MapChat, ("$id", id)).FirstOrDefault());

    public List<ChatMessageRow> GetChatMessages(string chatId) => With(null, t =>
    {
        var images = t.Query("""
            SELECT i.id, i.message_id, i.prompt FROM chat_images i JOIN chat_messages m ON m.id = i.message_id
            WHERE m.chat_id = $c ORDER BY i.rowid
            """, r => (Message: (long)r["message_id"], Info: new ChatImageInfo((string)r["id"], Str(r, "prompt"))), ("$c", chatId))
            .ToLookup(x => x.Message, x => x.Info);
        return t.Query("SELECT * FROM chat_messages WHERE chat_id = $c ORDER BY id", r =>
        {
            var id = (long)r["id"];
            return new ChatMessageRow(id, (string)r["role"], (string)r["text"], Str(r, "model"), ParseTs((string)r["at"]), images[id].ToList(),
                Str(r, "kind"), Str(r, "code"), Str(r, "output"));
        }, ("$c", chatId));
    });

    /// <summary>As the child types.</summary>
    public void SetChatProgram(string chatId, string? program) => With(null, t => t.Exec(
        "UPDATE chats SET program = $p WHERE id = $id", ("$id", chatId), ("$p", program)));

    /// <summary>
    /// Saves the child's text and the AI's answer with its pictures, in a new chat (titled after the first words) when
    /// <paramref name="chatId"/> is null. Only a full turn is saved. With <paramref name="lab"/>, the chat's program becomes
    /// the AI's new one, else the one the Code Lab sent.
    /// </summary>
    public string AddChatTurn(string? chatId, ChatAccount who, string userText, string answer, string model, List<NewChatImage> images, DateTimeOffset now,
        NewChatLab? lab = null)
    {
        using var t = Begin();
        if (chatId is null)
        {
            chatId = "chat_" + Guid.NewGuid().ToString("N");
            var title = string.Join(' ', userText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (title.Length > 60) title = title[..57].TrimEnd() + "…";
            t.Exec("INSERT INTO chats (id, device_id, user_sid, user_name, title, created, updated) VALUES ($id, $d, $s, $n, $t, $now, $now)",
                ("$id", chatId), ("$d", who.DeviceId), ("$s", who.UserSid), ("$n", who.UserName), ("$t", title), ("$now", Ts(now)));
        }
        else t.Exec("UPDATE chats SET updated = $now WHERE id = $id", ("$id", chatId), ("$now", Ts(now)));
        t.Exec("INSERT INTO chat_messages (chat_id, role, text, at, kind, code, output) VALUES ($c, 'user', $x, $at, $k, $code, $out)",
            ("$c", chatId), ("$x", userText), ("$at", Ts(now)), ("$k", lab?.Kind), ("$code", lab?.Program), ("$out", lab?.Output));
        t.Exec("INSERT INTO chat_messages (chat_id, role, text, model, at, code) VALUES ($c, 'assistant', $x, $m, $at, $code)",
            ("$c", chatId), ("$x", answer), ("$m", model), ("$at", Ts(now)), ("$code", lab?.AiProgram));
        if (lab != null)
            t.Exec("UPDATE chats SET program = $p WHERE id = $id", ("$id", chatId), ("$p", lab.AiProgram ?? lab.Program));
        var messageId = (long)t.Scalar("SELECT last_insert_rowid()")!;
        foreach (var img in images)
            t.Exec("INSERT INTO chat_images (id, message_id, mime, prompt, data) VALUES ($id, $m, $mime, $p, $data)",
                ("$id", "img_" + Guid.NewGuid().ToString("N")), ("$m", messageId), ("$mime", img.Mime), ("$p", img.Prompt), ("$data", img.Data));
        t.Commit();
        return chatId;
    }

    /// <summary>The child's Remove. The parents keep the chat.</summary>
    public bool HideChat(string id, DateTimeOffset now) =>
        With(null, t => t.Exec("UPDATE chats SET hidden = $now WHERE id = $id AND hidden IS NULL", ("$id", id), ("$now", Ts(now))) > 0);

    /// <summary>With the chat it belongs to, to check who can see it.</summary>
    public (string ChatId, string Mime, byte[] Data)? GetChatImage(string id) => With(null, t => t.Query("""
        SELECT m.chat_id, i.mime, i.data FROM chat_images i JOIN chat_messages m ON m.id = i.message_id WHERE i.id = $id
        """, r => ((string)r["chat_id"], (string)r["mime"], (byte[])r["data"]), ("$id", id)).Cast<(string, string, byte[])?>().FirstOrDefault());

    /// <summary>With their pictures.</summary>
    public int PruneChats(DateTimeOffset before) => With(null, t => t.Exec("DELETE FROM chats WHERE updated < $b", ("$b", Ts(before))));
}

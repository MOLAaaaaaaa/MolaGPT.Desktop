using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MolaGPT.Desktop.Services;

/// <summary>One account-scoped working copy. A revision always describes Base, never unsent edits.</summary>
public sealed class LocalSlideDraft
{
    private readonly string _folder;
    private JsonObject _receipts = new();
    public JsonObject Base { get; private set; } = new();
    public JsonObject Deck { get; private set; } = new();
    public int Revision { get; private set; }
    public bool CanEdit { get; set; }
    public bool ConversationDeleted { get; set; }
    public string? Conversation { get; set; }
    public bool Dirty => Revision > 0 && !JsonNode.DeepEquals(Base, Deck);

    public LocalSlideDraft(string root, string account, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        if (!SlidesEditorService.IsPresentationId(id)) throw new ArgumentException("无效的文稿 ID");
        _folder = Path.Combine(root, Hash(Encoding.UTF8.GetBytes(account)), id);
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public bool Read()
    {
        var file = Path.Combine(_folder, "draft.json");
        if (!File.Exists(file)) return false;
        var state = JsonNode.Parse(File.ReadAllBytes(file))!.AsObject();
        Base = state["base"]!.AsObject(); Deck = state["deck"]!.AsObject();
        Revision = (int)state["revision"]!;
        Conversation = (string?)state["conversation"];
        CanEdit = (bool)state["canEdit"]!;
        ConversationDeleted = (bool?)state["conversationDeleted"] ?? false;
        _receipts = state["uploads"]?.AsObject() ?? new();
        return true;
    }

    public void Write()
    {
        Directory.CreateDirectory(_folder);
        var state = new JsonObject
        {
            ["base"] = Base.DeepClone(),
            ["deck"] = Deck.DeepClone(),
            ["revision"] = Revision,
            ["conversation"] = Conversation,
            ["canEdit"] = CanEdit,
            ["conversationDeleted"] = ConversationDeleted,
            ["uploads"] = _receipts.DeepClone()
        };
        var file = Path.Combine(_folder, "draft.json");
        File.WriteAllText(file + ".tmp", state.ToJsonString(), new UTF8Encoding(false));
        File.Move(file + ".tmp", file, true);
    }

    public void Accept(JsonObject deck, int revision, bool replaceWorking)
    {
        Base = (JsonObject)deck.DeepClone();
        Revision = revision;
        if (replaceWorking) Deck = (JsonObject)deck.DeepClone();
    }

    public void SetWorking(JsonObject deck) => Deck = deck;

    public string AssetPath(string hash)
    {
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) throw new InvalidDataException("图片标识无效");
        return Path.Combine(_folder, "assets", hash.ToLowerInvariant());
    }

    public void CacheAsset(string hash, byte[] bytes)
    {
        if (Hash(bytes) != hash) throw new InvalidDataException("图片校验失败");
        var dest = AssetPath(hash);
        if (File.Exists(dest)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            try { File.Move(temp, dest); } catch (IOException) when (File.Exists(dest)) { }
        }
        finally { File.Delete(temp); }
    }

    public JsonObject? Uploaded(string hash) => _receipts[hash] as JsonObject;
    public void RememberUpload(string hash, JsonObject asset)
    {
        _receipts[hash] = asset.DeepClone();
        Write();
    }

    public static HashSet<string> UsedAssets(JsonNode content)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        Visit(content);
        return result;
        void Visit(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var child in array) Visit(child); }
            else if (node is JsonObject obj)
            {
                if ((string?)obj["type"] == "image" && (string?)obj["asset"] is { } id) result.Add(id);
                foreach (var child in obj) Visit(child.Value);
            }
        }
    }

    public static string Id(JsonNode? node) => (string)node!["id"]!;
}

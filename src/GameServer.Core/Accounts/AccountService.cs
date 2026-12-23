using System.Security.Cryptography;
using System.Text;

namespace GameServer.Core.Accounts;

public enum AuthError { None, NameTaken, InvalidName, WeakPassword, BadCredentials, CharacterNameTaken, InvalidCharacterName, LimitReached, NotFound, SessionInvalid, InvalidClass, InvalidLevel }

public readonly record struct Result<T>(T? Value, AuthError Error)
{
    public bool Ok => Error == AuthError.None;
    public static Result<T> Success(T v) => new(v, AuthError.None);
    public static Result<T> Fail(AuthError e) => new(default, e);
}

/// <summary>Registration, login (session tokens) and character management. Transport-agnostic.</summary>
public sealed class AccountService(IAccountStore store, TimeProvider? clock = null, int maxCharacters = 24, string league = "Standard")
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly object _gate = new();

    // The first playable area in Act 1.
    public static string StartingArea => "G1_1";

    /// <summary>How many characters an account may have before it buys more slots.</summary>
    public int MaxCharacters => maxCharacters;

    /// <summary>The most character slots an account can have: the login's 0x15 counts them in a byte, and the client's
    /// BackendErrors row TooManyCharacterSlots reads "You can not have more than 255 character slots on a single account."</summary>
    public const int CharacterSlotLimit = 255;

    /// <summary>The account's PoE2 character slots: <see cref="MaxCharacters"/> and the ones it bought
    /// (<see cref="Account.Poe2CharacterSlots"/>), at most <see cref="CharacterSlotLimit"/>.</summary>
    public int MaxCharactersOf(Guid accountId) =>
        Math.Clamp(maxCharacters + Math.Max(0, store.GetAccount(accountId)?.Poe2CharacterSlots ?? 0), 0, CharacterSlotLimit);

    public Result<Account> Register(string name, string password)
    {
        if (!ValidName(name, 3, 32)) return Result<Account>.Fail(AuthError.InvalidName);
        if (password is null || password.Length < 4) return Result<Account>.Fail(AuthError.WeakPassword);
        lock (_gate)
        {
            if (store.FindAccount(name) is not null) return Result<Account>.Fail(AuthError.NameTaken);
            var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var acc = new Account(Guid.NewGuid(), name, Hash(password, salt), salt, _clock.GetUtcNow(),
                DigestHash(ClientPasswordDigest(password), salt));
            store.AddAccount(acc);
            return Result<Account>.Success(acc);
        }
    }

    /// <summary>Sets an account's password (dev tool: no minimum length, so a local test account can use any text). Both
    /// stored hashes change with a new salt: the one for <see cref="Login"/> and the one for the official client's digest.</summary>
    public Result<Account> SetPassword(string name, string password)
    {
        if (password is null || password.Length == 0) return Result<Account>.Fail(AuthError.WeakPassword);
        lock (_gate)
        {
            if (store.FindAccount(name) is not { } acc) return Result<Account>.Fail(AuthError.NotFound);
            var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var changed = acc with
            {
                PasswordHash = Hash(password, salt), PasswordSalt = salt,
                ClientDigestHash = DigestHash(ClientPasswordDigest(password), salt),
            };
            store.UpdateAccount(changed);
            return Result<Account>.Success(changed);
        }
    }

    public Result<Session> Login(string name, string password)
    {
        var acc = store.FindAccount(name);
        if (acc is null || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(acc.PasswordHash), Encoding.UTF8.GetBytes(Hash(password ?? "", acc.PasswordSalt))))
            return Result<Session>.Fail(AuthError.BadCredentials);
        if (acc.ClientDigestHash is null)
            store.UpdateAccount(acc with { ClientDigestHash = DigestHash(ClientPasswordDigest(password!), acc.PasswordSalt) });
        return Result<Session>.Success(NewSession(acc));
    }

    /// <summary>Login as the official client does it: it sends <see cref="ClientPasswordDigest"/>, never the password.</summary>
    public Result<Session> LoginWithClientDigest(string name, ReadOnlySpan<byte> digest)
    {
        var acc = store.FindAccount(name);
        if (acc is null) return Result<Session>.Fail(AuthError.NotFound);
        if (acc.ClientDigestHash is null || digest.Length != 32 || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(acc.ClientDigestHash), Encoding.UTF8.GetBytes(DigestHash(digest, acc.PasswordSalt))))
            return Result<Session>.Fail(AuthError.BadCredentials);
        return Result<Session>.Success(NewSession(acc));
    }

    /// <summary>What the official client sends for a password: SHA-256 over its UTF-16LE text (client 0x140d05f70 → 0x140e23290).</summary>
    public static byte[] ClientPasswordDigest(string password) => SHA256.HashData(Encoding.Unicode.GetBytes(password));

    /// <summary>Persistent device-bound credential for the client's Remember Password path.
    /// Derived from the stored password verifier: survives restart, changes when the password changes.</summary>
    public byte[] SavedClientCredential(Guid accountId, ReadOnlySpan<byte> machineA, ReadOnlySpan<byte> machineB)
    {
        var acc = store.GetAccount(accountId) ?? throw new InvalidOperationException("Account no longer exists");
        if (machineA.Length != 32 || machineB.Length != 32) throw new ArgumentException("Expected 32-byte machine identifiers");
        byte[] binding = [.. Encoding.UTF8.GetBytes("LocalExile saved login v1"), .. acc.Id.ToByteArray(), .. machineA, .. machineB];
        return HMACSHA256.HashData(Convert.FromBase64String(acc.PasswordHash), binding);
    }

    public Result<Session> LoginWithSavedClientCredential(string name, ReadOnlySpan<byte> credential,
        ReadOnlySpan<byte> machineA, ReadOnlySpan<byte> machineB)
    {
        var acc = store.FindAccount(name);
        if (acc is null) return Result<Session>.Fail(AuthError.NotFound);
        if (credential.Length != 32 || machineA.Length != 32 || machineB.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(credential, SavedClientCredential(acc.Id, machineA, machineB)))
            return Result<Session>.Fail(AuthError.BadCredentials);
        return Result<Session>.Success(NewSession(acc));
    }

    /// <summary>Login without a password into the account the server is configured to trust, created on first use with a
    /// random password: the PoE2 Steam client sends only a Steam ticket, which cannot be checked offline.</summary>
    public Result<Session> LoginTrusted(string name)
    {
        lock (_gate)
        {
            var acc = store.FindAccount(name);
            if (acc is null)
            {
                var created = Register(name, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
                if (!created.Ok) return Result<Session>.Fail(created.Error);
                acc = created.Value!;
            }
            return Result<Session>.Success(NewSession(acc));
        }
    }

    /// <summary>Creates <paramref name="name"/> for an account that has no character; Success(null) when it has one. The
    /// check and the creation are one step, so two logins at once create it once.</summary>
    public Result<Character?> EnsureCharacter(Guid accountId, string name, CharacterClass cls)
    {
        lock (_gate)
        {
            if (store.CharactersOf(accountId).Count > 0) return Result<Character?>.Success(null);
            var created = CreateCharacter(accountId, name, cls);
            return created.Ok ? Result<Character?>.Success(created.Value) : Result<Character?>.Fail(created.Error);
        }
    }

    private Session NewSession(Account acc)
    {
        var now = _clock.GetUtcNow();
        var s = new Session(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)), acc.Id, now, now.AddHours(12));
        lock (_gate) _sessions[s.Token] = s;
        return s;
    }

    public Result<Session> Resume(string token)
    {
        lock (_gate)
        {
            if (token is not null && _sessions.TryGetValue(token, out var s) && s.ExpiresUtc > _clock.GetUtcNow())
                return Result<Session>.Success(s);
        }
        return Result<Session>.Fail(AuthError.SessionInvalid);
    }

    public Account? GetAccount(Guid accountId) => store.GetAccount(accountId);

    public IReadOnlyList<Character> Characters(Guid accountId) => store.CharactersOf(accountId);

    public Character? FindCharacter(string name) => store.FindCharacter(name);

    /// <summary>Creates a level 1 character in <paramref name="inLeague"/> (default: the service's league).</summary>
    public Result<Character> CreateCharacter(Guid accountId, string name, CharacterClass cls, string? inLeague = null)
    {
        if (!ValidName(name, 3, 23)) return Result<Character>.Fail(AuthError.InvalidCharacterName);
        if (!Enum.IsDefined(cls)) return Result<Character>.Fail(AuthError.InvalidClass);
        lock (_gate)
        {
            if (store.GetAccount(accountId) is null) return Result<Character>.Fail(AuthError.NotFound);
            int limit = MaxCharactersOf(accountId);
            if (store.CharactersOf(accountId).Count >= limit) return Result<Character>.Fail(AuthError.LimitReached);
            if (store.FindCharacter(name) is not null) return Result<Character>.Fail(AuthError.CharacterNameTaken);
            var now = _clock.GetUtcNow();
            var c = new Character(Guid.NewGuid(), accountId, name, cls, 1, inLeague ?? league, StartingArea, now, now);
            store.AddCharacter(c);
            return Result<Character>.Success(c);
        }
    }

    public Result<bool> DeleteCharacter(Guid accountId, Guid characterId)
    {
        var c = store.GetCharacter(characterId);
        if (c is null || c.AccountId != accountId) return Result<bool>.Fail(AuthError.NotFound);
        store.DeleteCharacter(characterId);
        return Result<bool>.Success(true);
    }

    /// <summary>Sets a character's level (1 to 100), found by name.</summary>
    public Result<Character> SetLevel(string characterName, int level)
    {
        if (level is < 1 or > 100) return Result<Character>.Fail(AuthError.InvalidLevel);
        // Read and write under one lock: SetLastTown changes the same record and must not undo this change.
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Level = level };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's quest flags (QuestFlags Ids), found by name.</summary>
    public Result<Character> SetQuestFlags(string characterName, IReadOnlyList<string> flags)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { QuestFlags = [.. flags.Distinct().Order()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's activated waypoints (WorldAreas Ids), found by name.</summary>
    public Result<Character> SetWaypoints(string characterName, IReadOnlyList<string> waypoints)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Waypoints = [.. waypoints.Distinct().Order()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's allocated passive nodes (PassiveSkillGraphIds), found by name.</summary>
    public Result<Character> SetPassives(string characterName, IReadOnlyList<int> nodes)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Passives = [.. nodes.Distinct().Order()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's socketed skill gems (Poe2Gems.Encode), found by name (wave 30).</summary>
    public Result<Character> SetGems(string characterName, IReadOnlyList<int> gems)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Gems = [.. gems.Distinct().Order()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's saved skill bar (slot &lt;&lt; 24 | skill id), found by name.</summary>
    public Result<Character> SetSkillSlots(string characterName, IReadOnlyList<int> slots)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { SkillSlots = [.. slots.Distinct().Order()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Sets a PoE2 character's active weapon set (0 or 1), found by name (wave 48).</summary>
    public Result<Character> SetWeaponSet(string characterName, int weaponSet)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { WeaponSet = (byte)Math.Clamp(weaponSet, 0, 1) };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's saved inventory, found by name, in one store write with whatever changed with
    /// it: the account's stash or guild stash (an item moved between them; waves 47 and 60), and the character's experience
    /// and gold (a vendor trade: the item and its price). What is null is left as it is.</summary>
    public Result<Character> SetItems(string characterName, IReadOnlyList<SavedItem> items, IReadOnlyList<SavedItem>? stash = null,
        IReadOnlyList<SavedItem>? guildStash = null, SavedProgress? progress = null)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Items = [.. items] };
            if (progress is not null) u = u with { Experience = progress.Experience, Gold = progress.Gold };
            if (stash is null && guildStash is null)
            {
                store.UpdateCharacter(u);
                return Result<Character>.Success(u);
            }
            if (store.GetAccount(c.AccountId) is not { } account) return Result<Character>.Fail(AuthError.NotFound);
            if (stash is not null) account = account with { Poe2Stash = [.. stash] };
            if (guildStash is not null) account = account with { Poe2GuildStash = [.. guildStash] };
            store.UpdateCharacterAndAccount(u, account);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's saved inventory and its account's stash together (wave 47).</summary>
    public Result<Character> SetItemsAndStash(string characterName, IReadOnlyList<SavedItem> items, IReadOnlyList<SavedItem> stash) =>
        SetItems(characterName, items, stash);

    /// <summary>Replaces the stash folders of a PoE2 character's account, found by the character's name (wave 53). The
    /// stash's items are left as they are.</summary>
    public Result<Account> SetStashFolders(string characterName, IReadOnlyList<SavedStashFolder> folders)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2StashFolders = [.. folders] };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Replaces the bought stash tabs of a PoE2 character's account (wave 57), with its shop points when
    /// <paramref name="points"/> is given (a purchase: the tabs and what they cost are saved in one write).</summary>
    public Result<Account> SetStashTabs(string characterName, IReadOnlyList<SavedStashTab> tabs, uint? points)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2StashTabs = [.. tabs], Poe2ShopPoints = points ?? account.Poe2ShopPoints };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Sets the shop points and owned microtransactions of a PoE2 character's account, found by the character's
    /// name (wave 56). The points are the account's, as the shop's are, not the character's.</summary>
    public Result<Account> SetShop(string characterName, uint points, IReadOnlyList<uint> microtransactions)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2ShopPoints = points, Poe2Microtransactions = [.. microtransactions.Distinct().Order()] };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Sets the lit checkpoints of one area of a PoE2 character, found by name (the other areas' are kept).</summary>
    public Result<Character> SetCheckpoints(string characterName, ushort area, IReadOnlyList<int> lit)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var others = (c.Poe2Checkpoints ?? []).Where(e => e.Area != area);
            var u = c with { Poe2Checkpoints = [.. others, .. lit.Count > 0 ? [new SavedCheckpointsPoe2(area, [.. lit.Distinct()])] : Array.Empty<SavedCheckpointsPoe2>()] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Completions only grow. A late or retried write must never undo a newer completion, reset the
    /// layout or follow a reused character name into another save.</summary>
    public Result<Character> SetAtlas(string characterName, Guid characterId, SavedAtlasPoe2 atlas)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            if (c.Id != characterId || atlas.Seed == 0 || c.Poe2Atlas is { Seed: not 0 } old && old.Seed != atlas.Seed)
                return Result<Character>.Fail(AuthError.SessionInvalid);
            var nodes = (c.Poe2Atlas?.Completed ?? []).Union(atlas.Completed).Order().ToArray();
            if (c.Poe2Atlas is { } known && known.Seed == atlas.Seed && known.Completed.SequenceEqual(nodes))
                return Result<Character>.Success(c);
            var u = c with { Poe2Atlas = new SavedAtlasPoe2(atlas.Seed, nodes) };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Replaces a PoE2 character's worn cosmetics, found by name (wave 56): one per slot, the last one given wins.</summary>
    public Result<Character> SetCosmetics(string characterName, IReadOnlyList<SavedCosmeticPoe2> cosmetics)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Poe2Cosmetics = [.. cosmetics.GroupBy(w => w.Slot).Select(g => g.Last()).OrderBy(w => w.Slot)] };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Sets the unopened mystery boxes of a PoE2 character's account, found by the character's name (wave 58):
    /// one MtxTypes HASH32 per box, duplicates kept.</summary>
    public Result<Account> SetMysteryBoxes(string characterName, IReadOnlyList<uint> boxes)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2MysteryBoxes = [.. boxes] };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Sets the bought character slots and the shop points of a PoE2 character's account, found by the
    /// character's name, in one write (wave 59: an Extra Character Slot is paid for and added together). The slots are
    /// clamped so the account has at most <see cref="CharacterSlotLimit"/>.</summary>
    public Result<Account> SetCharacterSlots(string characterName, int slots, uint points)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2CharacterSlots = Math.Clamp(slots, 0, Math.Max(0, CharacterSlotLimit - maxCharacters)), Poe2ShopPoints = points };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Renames one of the account's characters (PoE2's rename at character select, login 0x3d; wave 59): the
    /// new name follows <see cref="CreateCharacter"/>'s rules and is not another character's. A case-only change of its
    /// own name is allowed.</summary>
    public Result<Character> RenameCharacter(Guid accountId, string oldName, string newName)
    {
        if (!ValidName(newName, 3, 23)) return Result<Character>.Fail(AuthError.InvalidCharacterName);
        lock (_gate)
        {
            var c = store.CharactersOf(accountId).FirstOrDefault(x => string.Equals(x.Name, oldName, StringComparison.OrdinalIgnoreCase));
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            if (store.FindCharacter(newName) is { } other && other.Id != c.Id) return Result<Character>.Fail(AuthError.CharacterNameTaken);
            var u = c with { Name = newName };
            store.RenameCharacter(u, c.Name);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Sets (or, with null, removes) the guild of a PoE2 character's account, found by the character's name
    /// (wave 60). The guild stash's items are left as they are.</summary>
    public Result<Account> SetGuild(string characterName, SavedGuild? guild)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null || store.GetAccount(c.AccountId) is not { } account) return Result<Account>.Fail(AuthError.NotFound);
            var u = account with { Poe2Guild = guild };
            store.UpdateAccount(u);
            return Result<Account>.Success(u);
        }
    }

    /// <summary>Sets a PoE2 character's total experience and gold, found by name (wave 29).</summary>
    public Result<Character> SetProgress(string characterName, uint experience, uint gold)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            var u = c with { Experience = experience, Gold = gold };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Records the character's worn portrait variation (0 = the class's own), found by name.</summary>
    public Result<Character> SetPortrait(string characterName, ushort portrait)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            if (c.Portrait == portrait) return Result<Character>.Success(c);
            var u = c with { Portrait = portrait };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    /// <summary>Records the last town a character entered (a WorldAreas Id), found by name.</summary>
    public Result<Character> SetLastTown(string characterName, string townId)
    {
        lock (_gate)
        {
            var c = store.FindCharacter(characterName);
            if (c is null) return Result<Character>.Fail(AuthError.NotFound);
            if (c.LastTown == townId) return Result<Character>.Success(c);
            var u = c with { LastTown = townId };
            store.UpdateCharacter(u);
            return Result<Character>.Success(u);
        }
    }

    public Result<Character> Touch(Guid accountId, Guid characterId, string areaId)
    {
        var c = store.GetCharacter(characterId);
        if (c is null || c.AccountId != accountId) return Result<Character>.Fail(AuthError.NotFound);
        var u = c with { AreaId = areaId, LastPlayedUtc = _clock.GetUtcNow() };
        store.UpdateCharacter(u);
        return Result<Character>.Success(u);
    }

    private static bool ValidName(string? n, int min, int max) =>
        n is not null && n.Length >= min && n.Length <= max && n.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-');

    private static string DigestHash(ReadOnlySpan<byte> digest, string salt) => Hash(Convert.ToHexString(digest), salt);

    private static string Hash(string pw, string salt) =>
        Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(pw, Convert.FromBase64String(salt), 50_000, HashAlgorithmName.SHA256, 32));
}

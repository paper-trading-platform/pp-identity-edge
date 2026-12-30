using System.Text.Json;
using System.Text.RegularExpressions;
using Auth.Api.Domain;
using Auth.Tests.Persistence;
using Auth.Tests.Tokens;
using Microsoft.IdentityModel.Tokens;
using static Auth.Tests.Admin.AdminKit;

namespace Auth.Tests.Admin;

// The admin user API of contracts/openapi/admin-users.yaml, against the real application and a real PostgreSQL (docs/wp/E17.2.md).
[Collection(PostgresCollection.Name)]
public partial class AdminUsersTests(PostgresFixture pg)
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$")]
    private static partial Regex Rfc3339Utc();

    private static void AssertAdminUser(JsonElement body, Guid id, string email, string status, string[] roles)
    {
        ContractFiles.AssertValid(ContractFiles.Schema(AdminSchema, "AdminUser"), body);
        Assert.Equal(["bannedAt", "createdAt", "email", "id", "roles", "status"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal(email, body.GetProperty("email").GetString());
        Assert.Equal(status, body.GetProperty("status").GetString());
        Assert.Equal(roles, body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Matches(Rfc3339Utc(), body.GetProperty("createdAt").GetString()!);
        if (status == "banned") Assert.Matches(Rfc3339Utc(), body.GetProperty("bannedAt").GetString()!);
        else Assert.Equal(JsonValueKind.Null, body.GetProperty("bannedAt").ValueKind);
    }

    private static void AssertProblem(Reply reply, int status, string type)
    {
        Assert.Equal(status, reply.Status);
        Assert.Equal("application/problem+json", reply.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(type, reply.ProblemType);
        ContractFiles.AssertValid(ContractFiles.Schema("contracts/openapi/common.yaml", "Problem"), reply.Body);
    }

    // ---- permissions ----

    [Fact]
    public async Task The_admin_token_carries_users_manage_and_instruments_manage_and_the_trader_token_does_not()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "perm-admin@example.test", admin: true);
        var trader = await SignUpAsync(env, "perm-trader@example.test");
        var adminPerms = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(admin.Token).GetPayloadValue<string[]>("perms");
        var traderPerms = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(trader.Token).GetPayloadValue<string[]>("perms");
        Assert.Equal(["instruments:manage", "orders:write", "replay:control", "users:manage"], adminPerms);
        Assert.Equal(["orders:write"], traderPerms);
        Assert.Equal(["orders:write"], RolePermissions.For(["trader"]));
        Assert.Equal(["instruments:manage", "replay:control", "users:manage"], RolePermissions.For(["admin"]));
    }

    // ---- negative tests on every endpoint ----

    public static IEnumerable<object[]> Operations() =>
    [
        ["GET", "/admin/users"],
        ["GET", "/admin/users/{target}"],
        ["POST", "/admin/users/{target}/ban"],
        ["POST", "/admin/users/{target}/unban"],
    ];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Every_endpoint_is_401_without_a_valid_token_and_403_for_a_trader_and_for_other_permissions(string method, string path)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var trader = await SignUpAsync(env, "neg-trader@example.test");
        var victim = await SignUpAsync(env, "neg-victim@example.test");
        var url = path.Replace("{target}", victim.Id.ToString());
        var verb = new HttpMethod(method);

        Assert.Equal(401, (await CallAsync(env, verb, url, null)).Status);
        Assert.Equal(401, (await CallAsync(env, verb, url, "garbage")).Status);
        var forbidden = await CallAsync(env, verb, url, trader.Token);
        AssertProblem(forbidden, 403, "urn:pptrade:problem:forbidden");
        // an admin-ish token that lacks users:manage: replay:control is not enough
        var replayOnly = TestTokens.Create(trader.Id, ["replay:control", "instruments:manage"], ["admin"]);
        Assert.Equal(403, (await CallAsync(env, verb, url, replayOnly)).Status);
        // nothing happened to the victim
        Assert.Equal("active", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", victim.Id)));
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_banned_admin_with_a_still_valid_token_is_403_on_every_endpoint(string method, string path)
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "gone-admin@example.test", admin: true);
        var other = await SignUpAsync(env, "other-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "gone-victim@example.test");
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{admin.Id}/ban", other.Token)).Status); // another admin bans them
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", other.Token)).Status);

        var url = path.Replace("{target}", victim.Id.ToString());
        var reply = await CallAsync(env, new HttpMethod(method), url, admin.Token); // the token has users:manage and is not expired
        AssertProblem(reply, 403, "urn:pptrade:problem:forbidden");
        Assert.Contains("no-store", reply.Response.Headers.CacheControl?.ToString());
        // above all: the banned admin cannot undo their own ban or anyone else's
        Assert.Equal("banned", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", admin.Id)));
        Assert.Equal("banned", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", victim.Id)));
    }

    [Fact]
    public async Task A_banned_admin_cannot_unban_themselves()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "self-unban@example.test", admin: true);
        var other = await SignUpAsync(env, "self-unban-other@example.test", admin: true);
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{admin.Id}/ban", other.Token)).Status);
        Assert.Equal(403, (await PostAsync(env, $"/admin/users/{admin.Id}/unban", admin.Token)).Status);
        Assert.Equal("banned", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", admin.Id)));
    }

    [Fact]
    public async Task A_caller_who_no_longer_exists_is_403_even_with_users_manage_in_the_token()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var victim = await SignUpAsync(env, "ghost-victim@example.test");
        var ghost = TestTokens.Create(Guid.NewGuid(), ["users:manage"], ["admin"]);
        AssertProblem(await PostAsync(env, $"/admin/users/{victim.Id}/ban", ghost), 403, "urn:pptrade:problem:forbidden");
        Assert.Equal("active", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", victim.Id)));
    }

    // ---- getUser ----

    [Fact]
    public async Task GetUser_returns_the_identity_fields_and_nothing_else()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "get-admin@example.test", admin: true);
        var both = await SignUpAsync(env, "get-both@example.test", admin: true);
        var trader = await SignUpAsync(env, "get-trader@example.test");

        var one = await GetAsync(env, $"/admin/users/{trader.Id}", admin.Token);
        Assert.Equal(200, one.Status);
        Assert.Contains("no-store", one.Response.Headers.CacheControl?.ToString());
        AssertAdminUser(one.Body, trader.Id, "get-trader@example.test", "active", ["trader"]);
        var two = await GetAsync(env, $"/admin/users/{both.Id}", admin.Token);
        AssertAdminUser(two.Body, both.Id, "get-both@example.test", "active", ["admin", "trader"]); // roles are sorted
        Assert.DoesNotContain("password", one.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetUser_is_404_for_an_unknown_id_and_400_when_the_id_is_not_a_lower_case_uuid()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "get404-admin@example.test", admin: true);
        AssertProblem(await GetAsync(env, $"/admin/users/{Guid.NewGuid()}", admin.Token), 404, "urn:pptrade:problem:user-not-found");
        foreach (var bad in new[] { "not-a-uuid", admin.Id.ToString().ToUpperInvariant(), admin.Id.ToString("N"), "00000000-0000-0000-0000-00000000000g", admin.Id + "%20" })
        {
            var reply = await GetAsync(env, "/admin/users/" + bad, admin.Token);
            AssertProblem(reply, 400, "urn:pptrade:problem:validation");
            Assert.True(reply.Body.GetProperty("errors").TryGetProperty("userId", out _));
        }
        // the same id rules on ban and unban
        AssertProblem(await PostAsync(env, "/admin/users/not-a-uuid/ban", admin.Token), 400, "urn:pptrade:problem:validation");
        AssertProblem(await PostAsync(env, "/admin/users/" + admin.Id.ToString().ToUpperInvariant() + "/unban", admin.Token), 400, "urn:pptrade:problem:validation");
    }

    // ---- ban and unban ----

    [Fact]
    public async Task Ban_returns_the_banned_user_and_records_when()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "ban-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "ban-victim@example.test");
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var reply = await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        Assert.Equal(200, reply.Status);
        AssertAdminUser(reply.Body, victim.Id, "ban-victim@example.test", "banned", ["trader"]);
        var bannedAt = reply.Body.GetProperty("bannedAt").GetDateTimeOffset();
        Assert.InRange(bannedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(bannedAt, await ScalarAsync<DateTimeOffset>(env.ConnectionString, "SELECT banned_at FROM users WHERE id = @id", ("id", victim.Id)));
        var read = await GetAsync(env, $"/admin/users/{victim.Id}", admin.Token);
        AssertAdminUser(read.Body, victim.Id, "ban-victim@example.test", "banned", ["trader"]);
    }

    [Fact]
    public async Task A_ban_ends_the_session_at_once_login_refresh_me_and_a_stream_ticket_are_refused_and_an_unban_brings_back_login_only()
    {
        var address = await SharedValkey.AddressAsync();
        await using var env = await AuthEnv.CreateAsync(pg, new Dictionary<string, string?> { ["AUTH_REDIS_ADDR"] = address });
        var admin = await SignUpAsync(env, "flow-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "flow-victim@example.test");
        var second = await LoginAsync(env, victim.Email, victim.Password); // a second login: a second family
        Assert.Equal(200, (await GetAsync(env, "/me", victim.Token)).Status);
        Assert.Equal(2, await LiveTokensAsync(env, victim.Id));

        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);

        Assert.Equal(0, await LiveTokensAsync(env, victim.Id)); // every family
        var login = await LoginRawAsync(env, victim.Email, victim.Password);
        Assert.Equal(401, login.Status);
        Assert.Equal("urn:pptrade:problem:invalid-credentials", login.ProblemType);
        Assert.Equal(401, (await RefreshAsync(env, victim.Cookie)).Status);
        Assert.Equal(401, (await RefreshAsync(env, second.Cookie)).Status);
        Assert.Equal(401, (await GetAsync(env, "/me", victim.Token)).Status); // the access token is still valid, the user is not
        Assert.Equal(401, (await PostAsync(env, "/stream-ticket", victim.Token)).Status);
        // the other users are untouched
        Assert.Equal(200, (await GetAsync(env, "/me", admin.Token)).Status);

        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token)).Status);

        Assert.Equal(200, (await LoginRawAsync(env, victim.Email, victim.Password)).Status);
        Assert.Equal(401, (await RefreshAsync(env, victim.Cookie)).Status); // revoked tokens stay revoked
        Assert.Equal(401, (await RefreshAsync(env, second.Cookie)).Status);
        Assert.Equal(200, (await GetAsync(env, "/me", victim.Token)).Status);
        Assert.Equal(201, (await PostAsync(env, "/stream-ticket", victim.Token)).Status);
    }

    [Fact]
    public async Task An_unban_after_a_ban_that_stopped_before_revoking_still_leaves_the_old_refresh_tokens_dead()
    {
        // A ban that crashed between its two steps: the status is banned but the tokens were never revoked. The unban revokes them first.
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "half-ban-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "half-ban-victim@example.test");
        await ExecAsync(env.ConnectionString, "UPDATE users SET status = 'banned', banned_at = now() WHERE id = @id", ("id", victim.Id));
        Assert.True(await LiveTokensAsync(env, victim.Id) > 0);
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token)).Status);
        Assert.Equal(0, await LiveTokensAsync(env, victim.Id));
        Assert.Equal(401, (await RefreshAsync(env, victim.Cookie)).Status);
    }

    [Fact]
    public async Task A_repeated_ban_keeps_the_first_banned_at_and_changes_nothing()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "repeat-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "repeat-victim@example.test");
        var first = await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        var updatedAt = await ScalarAsync<DateTimeOffset>(env.ConnectionString, "SELECT updated_at FROM users WHERE id = @id", ("id", victim.Id));
        await Task.Delay(100);
        var second = await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        Assert.Equal(200, second.Status);
        Assert.Equal(first.Body.GetProperty("bannedAt").GetString(), second.Body.GetProperty("bannedAt").GetString());
        AssertAdminUser(second.Body, victim.Id, "repeat-victim@example.test", "banned", ["trader"]);
        Assert.Equal(updatedAt, await ScalarAsync<DateTimeOffset>(env.ConnectionString, "SELECT updated_at FROM users WHERE id = @id", ("id", victim.Id)));
    }

    [Fact]
    public async Task A_repeated_ban_revokes_a_token_that_slipped_through_an_earlier_one()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "slip-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "slip-victim@example.test");
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
        // a live token of a banned user (as if the first ban had stopped between its two steps)
        await ExecAsync(env.ConnectionString,
            "INSERT INTO refresh_tokens (id, user_id, token_hash, family_id, issued_at, expires_at) VALUES (gen_random_uuid(), @u, decode(repeat('ab', 32), 'hex'), gen_random_uuid(), now(), now() + interval '7 days')",
            ("u", victim.Id));
        Assert.Equal(1, await LiveTokensAsync(env, victim.Id));
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
        Assert.Equal(0, await LiveTokensAsync(env, victim.Id));
    }

    [Fact]
    public async Task Ban_of_yourself_is_409_cannot_ban_self_and_changes_nothing()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "self-admin@example.test", admin: true);
        var reply = await PostAsync(env, $"/admin/users/{admin.Id}/ban", admin.Token);
        AssertProblem(reply, 409, "urn:pptrade:problem:cannot-ban-self");
        Assert.Equal("active", await ScalarAsync<string>(env.ConnectionString, "SELECT status FROM users WHERE id = @id", ("id", admin.Id)));
        Assert.Equal(1, await LiveTokensAsync(env, admin.Id));
        Assert.Equal(200, (await GetAsync(env, "/me", admin.Token)).Status);
    }

    [Fact]
    public async Task An_admin_may_ban_another_admin_and_a_trader_cannot_ban_anyone()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var a = await SignUpAsync(env, "pair-a@example.test", admin: true);
        var b = await SignUpAsync(env, "pair-b@example.test", admin: true);
        var trader = await SignUpAsync(env, "pair-t@example.test");
        Assert.Equal(403, (await PostAsync(env, $"/admin/users/{a.Id}/ban", trader.Token)).Status);
        var reply = await PostAsync(env, $"/admin/users/{b.Id}/ban", a.Token);
        Assert.Equal(200, reply.Status);
        AssertAdminUser(reply.Body, b.Id, "pair-b@example.test", "banned", ["admin", "trader"]);
    }

    [Fact]
    public async Task Ban_and_unban_are_404_for_an_unknown_user()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "nf-admin@example.test", admin: true);
        AssertProblem(await PostAsync(env, $"/admin/users/{Guid.NewGuid()}/ban", admin.Token), 404, "urn:pptrade:problem:user-not-found");
        AssertProblem(await PostAsync(env, $"/admin/users/{Guid.NewGuid()}/unban", admin.Token), 404, "urn:pptrade:problem:user-not-found");
    }

    [Fact]
    public async Task Unban_clears_banned_at_is_idempotent_and_touches_nothing_on_an_active_user()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "unban-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "unban-victim@example.test");
        var untouched = await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token); // unbanning an active user
        Assert.Equal(200, untouched.Status);
        AssertAdminUser(untouched.Body, victim.Id, "unban-victim@example.test", "active", ["trader"]);
        Assert.Equal(1, await LiveTokensAsync(env, victim.Id)); // an unban never touches tokens

        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
        var unbanned = await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token);
        Assert.Equal(200, unbanned.Status);
        AssertAdminUser(unbanned.Body, victim.Id, "unban-victim@example.test", "active", ["trader"]);
        Assert.True(await ScalarAsync<bool>(env.ConnectionString, "SELECT banned_at IS NULL FROM users WHERE id = @id", ("id", victim.Id)));

        var updatedAt = await ScalarAsync<DateTimeOffset>(env.ConnectionString, "SELECT updated_at FROM users WHERE id = @id", ("id", victim.Id));
        await Task.Delay(100);
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token)).Status);
        Assert.Equal(updatedAt, await ScalarAsync<DateTimeOffset>(env.ConnectionString, "SELECT updated_at FROM users WHERE id = @id", ("id", victim.Id)));
        // a second ban starts a new ban time
        var again = await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token);
        Assert.Equal("banned", again.Body.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, again.Body.GetProperty("bannedAt").ValueKind);
    }

    // ---- logs ----

    [Fact]
    public async Task Ban_and_unban_log_one_line_each_with_the_ids_and_never_an_email_a_token_or_a_password()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "log-admin@example.test", admin: true);
        var victim = await SignUpAsync(env, "log-victim@example.test");
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/ban", admin.Token)).Status);
        Assert.Equal(200, (await PostAsync(env, $"/admin/users/{victim.Id}/unban", admin.Token)).Status);
        Assert.Equal(200, (await GetAsync(env, "/admin/users?q=" + Uri.EscapeDataString(victim.Email), admin.Token)).Status); // an admin who searches by a whole email: it must not reach a log
        Assert.Equal(200, (await GetAsync(env, $"/admin/users/{victim.Id}", admin.Token)).Status);
        Assert.Equal(403, (await PostAsync(env, $"/admin/users/{admin.Id}/ban", victim.Token)).Status);
        Assert.Equal(409, (await PostAsync(env, $"/admin/users/{admin.Id}/ban", admin.Token)).Status);

        var banLines = env.Logs.Lines.Where(l => l.StartsWith("admin user-ban ", StringComparison.Ordinal)).ToArray();
        var unbanLines = env.Logs.Lines.Where(l => l.StartsWith("admin user-unban ", StringComparison.Ordinal)).ToArray();
        Assert.Single(banLines);
        Assert.Single(unbanLines);
        foreach (var line in banLines.Concat(unbanLines))
        {
            Assert.Contains(admin.Id.ToString(), line);
            Assert.Contains(victim.Id.ToString(), line);
        }
        Assert.Contains("banned", banLines[0]);
        Assert.Contains("unbanned", unbanLines[0]);

        string[] secrets = [admin.Email, victim.Email, "example.test", admin.Token, victim.Token, admin.Cookie, victim.Cookie, admin.Password, victim.Password];
        foreach (var secret in secrets) Assert.DoesNotContain(env.Logs.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    // ---- list ----

    private static void Eq(string[] expected, string[] actual) => Assert.Equal(expected, actual);

    private static async Task<(string[] Emails, int Pages)> WalkAsync(AuthEnv env, string token, string query, int limit, bool validate = true)
    {
        var emails = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = "/admin/users?limit=" + limit + (query.Length > 0 ? "&" + query : "") + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await GetAsync(env, url, token);
            Assert.Equal(200, page.Status);
            if (validate) ContractFiles.AssertValid(ContractFiles.Schema(AdminSchema, "AdminUserPage"), page.Body);
            Assert.True(page.Body.GetProperty("items").GetArrayLength() <= limit);
            emails.AddRange(page.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("email").GetString()!));
            cursor = page.Body.GetProperty("nextCursor").GetString();
            pages++;
            Assert.True(pages < 100, "paging does not end");
        }
        while (cursor is not null);
        return (emails.ToArray(), pages);
    }

    private static DateTimeOffset T(int minute, int micro = 0) => new DateTimeOffset(2026, 1, 1, 10, minute, 0, TimeSpan.Zero).AddTicks(micro * 10L);

    [Fact]
    public async Task List_is_ordered_by_created_at_then_id_and_pages_without_repeats_or_gaps()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "zz-list-admin@example.test", admin: true); // created now: last
        // the same created_at to the microsecond: only the id separates them
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-000000000003"), "l3@example.test", T(5, 123456));
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-000000000001"), "l1@example.test", T(5, 123456));
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-000000000002"), "l2@example.test", T(5, 123456));
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-000000000009"), "l9@example.test", T(1)); // older: first
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-000000000004"), "l4@example.test", T(5, 123457)); // one microsecond later

        string[] expected = ["l9@example.test", "l1@example.test", "l2@example.test", "l3@example.test", "l4@example.test", "zz-list-admin@example.test"];
        var whole = await GetAsync(env, "/admin/users", admin.Token);
        Assert.Equal(200, whole.Status);
        Assert.Equal(expected, whole.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("email").GetString()!).ToArray());
        Assert.Equal(JsonValueKind.Null, whole.Body.GetProperty("nextCursor").ValueKind);
        Assert.Contains("no-store", whole.Response.Headers.CacheControl?.ToString());
        foreach (var limit in new[] { 1, 2, 3, 5, 6, 7 })
        {
            var (emails, pages) = await WalkAsync(env, admin.Token, "", limit);
            Assert.Equal(expected, emails);
            Assert.Equal((int)Math.Ceiling(expected.Length / (double)limit), pages); // the last page of an exact fit has no cursor, so no empty page follows
        }
    }

    [Fact]
    public async Task The_cursor_is_opaque_base64url_of_u1_created_at_microseconds_and_id_and_a_new_user_does_not_shift_the_pages()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "zz-cur-admin@example.test", admin: true);
        var id1 = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
        await InsertUserAsync(env.ConnectionString, id1, "c1@example.test", T(2, 5));
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-0000000000a2"), "c2@example.test", T(3));
        var page = await GetAsync(env, "/admin/users?limit=1", admin.Token);
        var cursor = page.Body.GetProperty("nextCursor").GetString()!;
        Assert.DoesNotContain('=', cursor);
        Assert.DoesNotContain('+', cursor);
        Assert.DoesNotContain('/', cursor);
        var micros = (T(2, 5).UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        Assert.Equal($"u1:{micros}:{id1}", Base64UrlEncoder.Decode(cursor));

        // a user created between two page requests (older than the cursor position) is not seen again, and nothing repeats
        await InsertUserAsync(env.ConnectionString, Guid.Parse("00000000-0000-4000-8000-0000000000a0"), "c0@example.test", T(0));
        var rest = new List<string>();
        string? next = cursor;
        while (next is not null)
        {
            var p = await GetAsync(env, "/admin/users?limit=1&cursor=" + next, admin.Token);
            rest.AddRange(p.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("email").GetString()!));
            next = p.Body.GetProperty("nextCursor").GetString();
        }
        Assert.Equal(["c2@example.test", "zz-cur-admin@example.test"], rest);
    }

    [Fact]
    public async Task List_filters_by_status()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "st-admin@example.test", admin: true);
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "st-banned1@example.test", T(1), "banned");
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "st-active1@example.test", T(2));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "st-banned2@example.test", T(3), "banned");
        Assert.Equal(["st-banned1@example.test", "st-banned2@example.test"], (await WalkAsync(env, admin.Token, "status=banned", 1)).Emails);
        Assert.Equal(["st-active1@example.test", "st-admin@example.test"], (await WalkAsync(env, admin.Token, "status=active", 50)).Emails);
        var banned = await GetAsync(env, "/admin/users?status=banned", admin.Token);
        Assert.All(banned.Body.GetProperty("items").EnumerateArray(), i => Assert.Equal("banned", i.GetProperty("status").GetString()));
        Assert.All(banned.Body.GetProperty("items").EnumerateArray(), i => Assert.Matches(Rfc3339Utc(), i.GetProperty("bannedAt").GetString()!));
    }

    [Fact]
    public async Task List_q_is_a_case_insensitive_literal_email_prefix_where_percent_underscore_and_backslash_are_ordinary()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "root-q@example.test", admin: true);
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "pct%b@example.test", T(1));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "pctxb@example.test", T(2));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "und_c@example.test", T(3));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "undzc@example.test", T(4));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "back\\slash@example.test", T(5));
        await InsertUserAsync(env.ConnectionString, Guid.NewGuid(), "backxslash@example.test", T(6));

        async Task<string[]> Q(string q) => (await WalkAsync(env, admin.Token, "q=" + Uri.EscapeDataString(q), 50, validate: false)).Emails; // the schema is checked elsewhere: a backslash is not an email per its `format`

        Eq(["pct%b@example.test"], await Q("pct%")); // % is not "anything"
        Eq(["pct%b@example.test", "pctxb@example.test"], await Q("PCT"));
        Eq([], await Q("%")); // not "everyone"
        Eq([], await Q("%b@example.test")); // a prefix, not a "contains"
        Eq(["und_c@example.test"], await Q("und_")); // _ is not "one character"
        Eq(["und_c@example.test"], await Q("UND_C"));
        Eq(["back\\slash@example.test"], await Q("back\\")); // the escape character itself
        Eq(["back\\slash@example.test", "backxslash@example.test"], await Q("back")); // created order
        Eq([], await Q("example.test"));
        Eq(["root-q@example.test"], await Q("root"));
        Eq([], await Q("nobody"));
    }

    [Fact]
    public async Task List_rejects_a_bad_status_limit_q_or_cursor_with_a_validation_problem()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "bad-admin@example.test", admin: true);
        var good = (await GetAsync(env, "/admin/users?limit=1", admin.Token)).Body.GetProperty("nextCursor");
        Assert.Equal(JsonValueKind.Null, good.ValueKind); // one user only
        var id = Guid.NewGuid();
        string Cursor(string raw) => Base64UrlEncoder.Encode(raw);
        string[] bad =
        [
            "status=frozen", "status=", "status=ACTIVE", "status=active&status=banned",
            "limit=0", "limit=101", "limit=-1", "limit=abc", "limit=", "limit=1.5", "limit=1&limit=2",
            "q=", "q=" + new string('a', 255), "q=a&q=b",
            "cursor=", "cursor=garbage", "cursor=!!!", "cursor=" + Cursor("u2:1:" + id), "cursor=" + Cursor("u1:abc:" + id), "cursor=" + Cursor("u1:1:not-a-guid"),
            "cursor=" + Cursor("u1:-5:" + id), "cursor=" + Cursor("u1:1"), "cursor=" + Cursor("u1:1:" + id + ":x"), "cursor=" + Cursor("u1:99999999999999999999:" + id),
            "cursor=" + Cursor("u1:1:" + id.ToString().ToUpperInvariant()), "cursor=" + new string('a', 513), "cursor=a&cursor=b",
        ];
        foreach (var query in bad)
        {
            var reply = await GetAsync(env, "/admin/users?" + query, admin.Token);
            AssertProblem(reply, 400, "urn:pptrade:problem:validation");
        }
        // the edges that are fine
        Assert.Equal(200, (await GetAsync(env, "/admin/users?limit=1", admin.Token)).Status);
        Assert.Equal(200, (await GetAsync(env, "/admin/users?limit=100", admin.Token)).Status);
        Assert.Equal(200, (await GetAsync(env, "/admin/users?q=" + new string('a', 254), admin.Token)).Status);
        Assert.Equal(200, (await GetAsync(env, "/admin/users?cursor=" + Cursor("u1:1:" + id), admin.Token)).Status);
    }

    [Fact]
    public async Task List_returns_the_roles_of_each_user_sorted()
    {
        await using var env = await AuthEnv.CreateAsync(pg);
        var admin = await SignUpAsync(env, "roles-admin@example.test", admin: true);
        var trader = await SignUpAsync(env, "roles-trader@example.test");
        var page = await GetAsync(env, "/admin/users", admin.Token);
        var byEmail = page.Body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("email").GetString()!);
        Assert.Equal(["admin", "trader"], byEmail["roles-admin@example.test"].GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Equal(["trader"], byEmail["roles-trader@example.test"].GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToArray());
        Assert.Equal(trader.Id, byEmail["roles-trader@example.test"].GetProperty("id").GetGuid());
    }
}

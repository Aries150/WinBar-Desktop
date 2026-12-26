using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Tasks.v1;
using Google.Apis.Util.Store;

namespace WinBar
{
    // One desktop client and one signed-in account. The SDK also uses this store for token refreshes.
    internal sealed class GoogleAccount(Guid session) : IDataStore
    {
        private static string FileFor(string name) => Path.Combine(Config.Dir, "google", name + ".dat");
        public static bool Configured => File.Exists(FileFor("client"));
        public static bool Connected => Configured && File.Exists(FileFor("token"));
        internal static bool HasChanges => Read<TaskOutbox>("changes") is { Changes.Count: > 0 };

        // The key stays with this login when OAuth rotates its access token. Older credentials
        // get a deterministic key until the SDK next saves them, without rewriting them at startup.
        internal static Guid Session
        {
            get
            {
                var token = Read<JsonObject>("token") ?? throw new InvalidDataException();
                if (token["WinBarSession"] is { } id) return id.GetValue<Guid>();
                string key = (token["RefreshToken"] ?? token["AccessToken"])?.GetValue<string>() ?? throw new InvalidDataException();
                return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
            }
        }

        internal static void Write<T>(string name, T value)
        {
            string path = FileFor(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, true);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        internal static T? Read<T>(string name)
        {
            string path = FileFor(name);
            try
            {
                return JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser))
                    ?? throw new InvalidDataException();
            }
            catch (FileNotFoundException) { return default; }
            catch (DirectoryNotFoundException) { return default; }
        }

        internal static void Import(string path)
        {
            if (Connected) throw new InvalidOperationException("请先断开当前账号。");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!doc.RootElement.TryGetProperty("installed", out var client) ||
                !client.TryGetProperty("client_id", out var id) ||
                !client.TryGetProperty("client_secret", out var secret))
                throw new InvalidDataException("请选择 Google Cloud 下载的桌面应用客户端 JSON。");
            ImportDesktopClient(id.GetString(), secret.GetString());
        }

        internal static void ImportDesktopClient(string? id, string? secret)
        {
            if (Connected || GoogleAgenda.Busy) throw new InvalidOperationException("请先断开当前账号。");
            id = id?.Trim();
            secret = secret?.Trim();
            if (id?.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) != true ||
                string.IsNullOrWhiteSpace(secret) || secret.Contains('*') || secret.Contains('•') || secret.Contains('…'))
                throw new InvalidDataException("请输入完整的桌面客户端 ID 和密钥。");
            Write("client", new ClientSecrets { ClientId = id, ClientSecret = secret });
        }

        internal static void Forget()
        {
            if (HasChanges) throw new IOException("仍有待同步的修改。");
            File.Delete(FileFor("changes"));
            File.Delete(FileFor("cache"));
            File.Delete(FileFor("token"));
        }

        private sealed class Browser : LocalServerCodeReceiver
        {
            protected override bool OpenBrowser(string url)
            {
                AppLauncher.Open(url);
                return true;
            }
        }

        internal static async Task<UserCredential> AuthorizeAsync(bool interactive, CancellationToken ct)
        {
            var flow = new PkceGoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = Read<ClientSecrets>("client") ?? throw new InvalidDataException(),
                Scopes = new[] { TasksService.Scope.Tasks, CalendarService.Scope.CalendarEventsOwnedReadonly },
                DataStore = new GoogleAccount(interactive ? Guid.NewGuid() : Session)
            });
            try
            {
                // Never open a browser while starting WinBar or refreshing in the background.
                if (!interactive)
                    return new UserCredential(flow, "winbar", Read<TokenResponse>("token") ?? throw new InvalidDataException());
                return await new AuthorizationCodeInstalledApp(flow, new Browser()).AuthorizeAsync("winbar", ct);
            }
            catch { flow.Dispose(); throw; }
        }

        public Task StoreAsync<T>(string key, T value)
        {
            var token = JsonSerializer.SerializeToNode(value)!.AsObject();
            token["WinBarSession"] = session;
            Write("token", token);
            return Task.CompletedTask;
        }
        public Task<T> GetAsync<T>(string key) => Task.FromResult(Read<T>("token")!);
        public Task DeleteAsync<T>(string key) => ClearAsync();
        public Task ClearAsync() { Forget(); return Task.CompletedTask; }
    }
}

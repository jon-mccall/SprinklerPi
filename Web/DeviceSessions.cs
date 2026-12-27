using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SprinklerWeb;

internal sealed class DeviceSessions
{
    private const string CookieName = "__Host-sprinkler";
    private readonly object gate = new();
    private readonly string file;
    private readonly byte[] key;
    private readonly TimeProvider clock;
    private List<Device> devices;
    private DateTimeOffset lastSave;

    private record Device(Guid Id, string Name, string Digest, DateTimeOffset LastUsed,
        DateTimeOffset Expires, bool Remember);
    internal record Registration(string Name, bool Remember);

    public DeviceSessions(string directory, string controlKey, TimeProvider clock)
    {
        this.clock = clock;
        file = Path.Combine(directory, "devices.json");
        key = Encoding.UTF8.GetBytes(controlKey);
        devices = File.Exists(file) ? JsonSerializer.Deserialize<List<Device>>(File.ReadAllBytes(file)) ?? [] : [];
    }

    public bool CorrectKey(HttpRequest request)
    {
        var value = request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ", StringComparison.Ordinal) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value[7..]), key);
    }

    private string Digest(string token) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(token)));

    private Device? Find(HttpRequest request)
    {
        var token = request.Cookies[CookieName];
        if (!request.IsHttps || token?.Length != 64) return null;
        var digest = Digest(token);
        var now = clock.GetUtcNow();
        return devices.FirstOrDefault(d => d.Expires > now && d.Digest == digest);
    }

    public bool Authorized(HttpRequest request)
    {
        lock (gate)
        {
            var current = Find(request);
            if (current == null) return false;
            // Status polls run every second. Batch last-use writes on the SD card.
            var now = clock.GetUtcNow();
            if (now - current.LastUsed > TimeSpan.FromMinutes(1))
            {
                devices[devices.IndexOf(current)] = current with { LastUsed = now };
                if (current.Remember && now - lastSave >= TimeSpan.FromMinutes(30))
                {
                    Save(devices);
                }
            }
            return true;
        }
    }

    private void Save(List<Device> next)
    {
        var temp = file + ".tmp";
        var now = clock.GetUtcNow();
        next = next.Where(d => d.Expires > now).ToList();
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(next.Where(d => d.Remember)));
        File.Move(temp, file, true);
        devices = next;
        lastSave = now;
    }

    private static CookieOptions Options() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true
    };

    public IResult Unlock(HttpContext context, Registration input)
    {
        if (!CorrectKey(context.Request)) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 60) return Results.BadRequest();
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var previous = Find(context.Request);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var lifetime = input.Remember ? TimeSpan.FromDays(365) : TimeSpan.FromHours(12);
            var current = new Device(Guid.NewGuid(), input.Name.Trim(), Digest(token), now, now + lifetime, input.Remember);
            Save([.. devices.Where(d => d != previous), current]);
            var options = Options();
            if (input.Remember) options.MaxAge = lifetime;
            context.Response.Cookies.Append(CookieName, token, options);
            return Results.NoContent();
        }
    }

    public IResult List(HttpContext context)
    {
        lock (gate)
        {
            var current = Find(context.Request);
            if (current == null) return Results.Unauthorized();
            return Results.Json(devices.Where(d => d.Expires > clock.GetUtcNow()).Select(d =>
                new { d.Id, d.Name, d.LastUsed, d.Expires, d.Remember, Current = d.Id == current.Id }).ToArray());
        }
    }

    public IResult Remove(HttpContext context, Guid? id)
    {
        lock (gate)
        {
            var current = Find(context.Request);
            if (id != null && current == null) return Results.Unauthorized();
            var target = id ?? current?.Id;
            if (target != null) Save(devices.Where(d => d.Id != target).ToList());
            if (id == null || target == current?.Id) context.Response.Cookies.Delete(CookieName, Options());
            return Results.NoContent();
        }
    }
}

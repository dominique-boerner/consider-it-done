using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ConsiderItDone.Queue;

/// <summary>The machine of a developer, joined to the server with <c>cid login</c>: one for each.</summary>
/// <param name="Person">The id their identity provider gave the developer.</param>
/// <param name="MachineName">What the machine called itself when it was joined.</param>
/// <param name="SeenAt">When a request last came with its token; null where none did yet.</param>
public sealed record Machine(string Person, string Name, string FullName, string MachineName, DateTimeOffset CreatedAt, DateTimeOffset? SeenAt);

/// <summary>What a machine is told when it starts to log in: the code it keeps to itself, and the one its developer confirms in the browser.</summary>
public sealed record LoginCodes(string DeviceCode, string UserCode);

/// <summary>A login that waits to be confirmed, as the page shows it to whoever typed its code.</summary>
public sealed record WaitingLogin(string UserCode, string MachineName, DateTimeOffset StartedAt);

public enum LoginState
{
    /// <summary>Nobody confirmed the code yet.</summary>
    Waiting,

    /// <summary>Confirmed: the machine is joined, and this one answer holds its token.</summary>
    Joined,

    /// <summary>No such login: never started, too old, or its token was handed out already.</summary>
    Gone,
}

public sealed record LoginAnswer(LoginState State, string? Token = null, Person? Person = null);

/// <summary>
/// The machines of the developers and their tokens. A machine logs in as <c>gh auth login</c> does:
/// it asks for a code, its developer confirms the code on a page of the server where they are signed
/// in, and the machine gets a token of its own. Of a token the server keeps only a hash. A developer
/// has one machine: a login on another takes the place of the one before, whose token stops working.
/// </summary>
public sealed class Machines(QueueStore store, TimeProvider time)
{
    /// <summary>How long a login waits to be confirmed.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    /// <summary>How many logins may wait at once; nobody has to be signed in to start one.</summary>
    public const int MostWaiting = 500;

    /// <summary>The beginning of every token of a machine, by which it is told from the token of the team.</summary>
    public const string TokenPrefix = "cid_";

    // Without vowels and without what is read as something else, so that a code is no word and is typed right.
    private const string Alphabet = "BCDFGHJKLMNPQRSTVWXZ";

    /// <summary>Starts a login for a machine; null where too many wait already.</summary>
    public LoginCodes? Start(string machine)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        QueueStore.Execute(connection, "DELETE FROM logins WHERE created_at < $oldest", ("$oldest", QueueStore.Stamp(time.GetUtcNow() - Patience)));
        using (var count = QueueStore.Command(connection, "SELECT COUNT(*) FROM logins"))
        {
            if ((long)count.ExecuteScalar()! >= MostWaiting) return null;
        }

        var device = Secret();
        string user;
        do
        {
            user = string.Concat(RandomNumberGenerator.GetItems<char>(Alphabet, 8));
        } while (Exists(connection, user));

        QueueStore.Execute(connection,
            "INSERT INTO logins (device_hash, user_code, machine, created_at) VALUES ($device, $user, $machine, $now)",
            ("$device", Hash(device)),
            ("$user", user),
            ("$machine", Shown(machine)),
            ("$now", QueueStore.Stamp(time.GetUtcNow())));
        transaction.Commit();
        return new LoginCodes(device, $"{user[..4]}-{user[4..]}");
    }

    /// <summary>The login a code is of, while it waits to be confirmed; null where there is none.</summary>
    public WaitingLogin? Waiting(string userCode)
    {
        using var connection = store.Open();
        using var command = QueueStore.Command(connection,
            "SELECT user_code, machine, created_at FROM logins WHERE user_code = $user AND person IS NULL AND created_at >= $oldest",
            ("$user", Typed(userCode)),
            ("$oldest", QueueStore.Stamp(time.GetUtcNow() - Patience)));
        using var row = command.ExecuteReader();
        return row.Read() ? new WaitingLogin(row.GetString(0), row.GetString(1), QueueStore.Time(row.GetString(2))) : null;
    }

    /// <summary>Confirms a login as <paramref name="person"/>, who typed its code; false where no login waits under it.</summary>
    public bool Confirm(string userCode, Person person)
    {
        using var connection = store.Open();
        return QueueStore.Execute(connection, """
            UPDATE logins SET person = $person, name = $name, full_name = $full
            WHERE user_code = $user AND person IS NULL AND created_at >= $oldest
            """,
            ("$person", person.Id),
            ("$name", person.Name),
            ("$full", person.FullName),
            ("$user", Typed(userCode)),
            ("$oldest", QueueStore.Stamp(time.GetUtcNow() - Patience))) == 1;
    }

    /// <summary>
    /// What a machine is told when it asks whether its login was confirmed. Once it was, the machine
    /// is joined, in the place of the one its developer had before, and the token is handed out
    /// this one time.
    /// </summary>
    public LoginAnswer Redeem(string deviceCode)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var device = Hash(deviceCode);
        string? person, name, full, machine;
        using (var command = QueueStore.Command(connection,
                   "SELECT person, name, full_name, machine FROM logins WHERE device_hash = $device AND created_at >= $oldest",
                   ("$device", device),
                   ("$oldest", QueueStore.Stamp(time.GetUtcNow() - Patience))))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return new LoginAnswer(LoginState.Gone);
            (person, name, full, machine) = (QueueStore.OrNull(row, 0), QueueStore.OrNull(row, 1), QueueStore.OrNull(row, 2), row.GetString(3));
        }

        if (person is null) return new LoginAnswer(LoginState.Waiting);

        var token = TokenPrefix + Secret();
        QueueStore.Execute(connection, "DELETE FROM logins WHERE device_hash = $device", ("$device", device));
        QueueStore.Execute(connection, """
            INSERT INTO machines (person, name, full_name, machine, token_hash, created_at, seen_at)
            VALUES ($person, $name, $full, $machine, $token, $now, NULL)
            ON CONFLICT (person) DO UPDATE SET
                name = excluded.name, full_name = excluded.full_name, machine = excluded.machine,
                token_hash = excluded.token_hash, created_at = excluded.created_at, seen_at = NULL
            """,
            ("$person", person),
            ("$name", name ?? person),
            ("$full", full ?? name ?? person),
            ("$machine", machine),
            ("$token", Hash(token)),
            ("$now", QueueStore.Stamp(time.GetUtcNow())));
        transaction.Commit();
        return new LoginAnswer(LoginState.Joined, token, new Person(person, name ?? person, full ?? name ?? person, false));
    }

    /// <summary>Whose machine a token is of; null for a token no machine has. Notes that the machine was seen, once a minute at most.</summary>
    public Person? Of(string token)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return null;
        using var connection = store.Open();
        var hash = Hash(token);
        Person? person;
        DateTimeOffset? seen;
        using (var command = QueueStore.Command(connection, "SELECT person, name, full_name, seen_at FROM machines WHERE token_hash = $token", ("$token", hash)))
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            person = new Person(row.GetString(0), row.GetString(1), row.GetString(2), false);
            seen = QueueStore.OrNull(row, 3) is { } at ? QueueStore.Time(at) : null;
        }

        var now = time.GetUtcNow();
        if (seen is null || now - seen > TimeSpan.FromMinutes(1))
            QueueStore.Execute(connection, "UPDATE machines SET seen_at = $now WHERE token_hash = $token", ("$now", QueueStore.Stamp(now)), ("$token", hash));
        return person;
    }

    /// <summary>The machine of a developer; null where they joined none.</summary>
    public Machine? Get(string person) => All().FirstOrDefault(machine => machine.Person == person);

    /// <summary>The machines of everyone, by the names of their developers.</summary>
    public IReadOnlyList<Machine> All()
    {
        using var connection = store.Open();
        using var command = QueueStore.Command(connection, "SELECT person, name, full_name, machine, created_at, seen_at FROM machines ORDER BY full_name COLLATE NOCASE, person");
        using var row = command.ExecuteReader();
        var machines = new List<Machine>();
        while (row.Read())
        {
            machines.Add(new Machine(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                QueueStore.Time(row.GetString(4)), QueueStore.OrNull(row, 5) is { } seen ? QueueStore.Time(seen) : null));
        }

        return machines;
    }

    /// <summary>Withdraws the machine of a developer: its token stops working. False where they have none.</summary>
    public bool Withdraw(string person)
    {
        using var connection = store.Open();
        return QueueStore.Execute(connection, "DELETE FROM machines WHERE person = $person", ("$person", person)) == 1;
    }

    private static bool Exists(SqliteConnection connection, string userCode)
    {
        using var command = QueueStore.Command(connection, "SELECT 1 FROM logins WHERE user_code = $user", ("$user", userCode));
        return command.ExecuteScalar() is not null;
    }

    /// <summary>A code as it was typed: in capitals, without the hyphen and whatever else is no letter of a code.</summary>
    private static string Typed(string code) => string.Concat(code.ToUpperInvariant().Where(Alphabet.Contains));

    /// <summary>The name of a machine as it is kept and shown: one line of no more than 64 characters.</summary>
    private static string Shown(string machine)
    {
        var line = string.Concat(machine.Where(letter => !char.IsControl(letter))).Trim();
        return line.Length == 0 ? "a machine without a name" : line.Length > 64 ? line[..64] : line;
    }

    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}

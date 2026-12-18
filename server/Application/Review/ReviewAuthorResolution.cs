using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #346 (design 11.5): who is behind a pull request a service account opened. The code signals, in order: a <c>Requested by:</c>
/// line in the body, <c>Co-authored-by</c> trailers, commit authors and committers, the owner of the card (ticket) whose key is in the
/// title or branch, then the branch prefix. AI tools' and the host's own
/// identities, the opening account and other service accounts never count. One person named: they are the author, and the first signal
/// that named them decides. Several: the result is a conflict, which the caller hands to a model (the first person of the first signal
/// stands when it cannot ask). None: the author is unknown.
/// </summary>
public static class ReviewAuthorResolution
{
    public const string RequestedBy = "requested-by";
    public const string CoAuthoredBy = "co-authored-by";
    public const string CommitAuthor = "commit-author";
    public const string Ticket = "ticket";
    public const string Branch = "branch";
    public const string Model = "model";
    public const string Unknown = "unknown";

    /// <summary>The code signals in the order they decide.</summary>
    public static readonly IReadOnlyList<string> SignalOrder = [RequestedBy, CoAuthoredBy, CommitAuthor, Ticket, Branch];

    /// <summary>The most ticket keys read from a title and branch.</summary>
    public const int MaxTicketKeys = 5;

    private static readonly Regex TicketKey = new(@"(?<![A-Za-z0-9])(?<key>[A-Za-z][A-Za-z0-9]{1,9}-\d{1,7})(?![0-9])",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly Regex CoAuthorTrailer = new(@"(?im)^\s*co-authored-by\s*:\s*(?<name>[^<\r\n]*?)\s*(?:<(?<email>[^>\r\n]*)>)?\s*$",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly Regex NoReplyEmail = new(@"^(?:\d+\+)?(?<login>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))@users\.noreply\.github\.com$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex LoginSyntax = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>A person the instance knows: their login, display name and email (the Users table).</summary>
    public sealed record Person(string Login, string? DisplayName, string? Email);

    /// <summary>A card (ticket) a key in the title or branch named, and the person it names: its owner, else its creator.</summary>
    public sealed record TicketPerson(string Key, string Login);

    /// <summary>What the resolution reads.</summary>
    /// <param name="KnownLogins">Logins known apart from <paramref name="Directory"/> (team members synced from the code host).</param>
    public sealed record Input(
        string OpenedBy,
        string? Body,
        string? HeadRef,
        IReadOnlyList<CodeHostCommit> Commits,
        IReadOnlyList<Person> Directory,
        IReadOnlyCollection<string> KnownLogins,
        IReadOnlyList<string> ServiceAccounts,
        IReadOnlyList<string> IgnoreIdentities,
        IReadOnlyList<string> RequestedByPatterns)
    {
        /// <summary>The cards whose keys the title or branch carries (<see cref="TicketKeys"/>), with their person.</summary>
        public IReadOnlyList<TicketPerson> Tickets { get; init; } = [];
    }

    /// <summary>One person a signal named, with what it read (the line, the trailer or the commit).</summary>
    public sealed record Candidate(string Login, string Signal, string Evidence);

    /// <summary>
    /// The person (null: unknown), their display name when the directory has one, the deciding signal (<see cref="Unknown"/> when none
    /// named anyone), every candidate in signal order, and whether the signals named more than one person.
    /// </summary>
    public sealed record Outcome(string? Login, string? DisplayName, string By, IReadOnlyList<Candidate> Candidates, bool Conflict)
    {
        /// <summary>The distinct people named, in signal order.</summary>
        public IReadOnlyList<string> People => Candidates.Select(c => c.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static Outcome Resolve(Input input)
    {
        var directory = new Directory(input);
        var candidates = new List<Candidate>();
        void Add(string? login, string signal, string evidence)
        {
            if (login is null || directory.Excluded(login, null, null))
                return;
            var canonical = directory.Canonical(login);
            if (!candidates.Any(c => c.Signal == signal && string.Equals(c.Login, canonical, StringComparison.OrdinalIgnoreCase)))
                candidates.Add(new Candidate(canonical, signal, Short(evidence)));
        }

        foreach (var (pattern, text) in RequestedByLines(input.Body, input.RequestedByPatterns))
            Add(directory.FromMention(text), RequestedBy, $"{pattern}{text}");

        foreach (var commit in input.Commits)
            foreach (Match trailer in CoAuthorTrailer.Matches(commit.Message))
            {
                var name = trailer.Groups["name"].Value.Trim();
                var email = trailer.Groups["email"].Success ? trailer.Groups["email"].Value.Trim() : null;
                if (!directory.Excluded(null, email, name))
                    Add(directory.FromIdentity(name, email, null), CoAuthoredBy, trailer.Value.Trim());
            }

        foreach (var commit in input.Commits)
            foreach (var (person, role) in new[] { (commit.Author, "author"), (commit.Committer, "committer") })
                if (person is not null && !directory.Excluded(person.Login, person.Email, person.Name))
                    Add(directory.FromIdentity(person.Name, person.Email, person.Login), CommitAuthor,
                        $"{role} of {Abbrev(commit.Sha)}: {person.Name} <{person.Email}>{(person.Login is { } l ? $" (@{l})" : "")}");

        foreach (var ticket in input.Tickets)
            Add(ticket.Login, Ticket, $"{ticket.Key} belongs to @{ticket.Login}");

        if (input.HeadRef?.Split('/', 2) is [var prefix, _] && directory.Known(prefix))
            Add(prefix, Branch, input.HeadRef);

        var people = candidates.Select(c => c.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (people.Count == 0)
            return new Outcome(null, null, Unknown, candidates, false);
        var first = SignalOrder.Select(signal => candidates.FirstOrDefault(c => c.Signal == signal)).First(c => c is not null)!;
        return new Outcome(first.Login, directory.DisplayName(first.Login), first.Signal, candidates, people.Count > 1);
    }

    /// <summary>The ticket keys (<c>CARD-1860</c>, <c>PAY-42</c>) in a title and a branch, upper case, title first, at most <see cref="MaxTicketKeys"/>.</summary>
    public static IReadOnlyList<string> TicketKeys(string? title, string? headRef) =>
        new[] { title, headRef }.Where(text => !string.IsNullOrEmpty(text))
            .SelectMany(text => TicketKey.Matches(text!).Select(m => m.Groups["key"].Value.ToUpperInvariant()))
            .Distinct(StringComparer.Ordinal).Take(MaxTicketKeys).ToList();

    /// <summary>The signal that named <paramref name="login"/> first, in signal order.</summary>
    public static string SignalFor(Outcome outcome, string login) =>
        SignalOrder.FirstOrDefault(s => outcome.Candidates.Any(c => c.Signal == s && string.Equals(c.Login, login, StringComparison.OrdinalIgnoreCase)))
        ?? Unknown;

    /// <summary>Whether <paramref name="login"/> matches one of the globs (<c>*</c> any run of characters, case-insensitive).</summary>
    public static bool Matches(string? login, IEnumerable<string> globs) =>
        login is { Length: > 0 } && globs.Any(g => Glob(g).IsMatch(login.Trim().TrimStart('@')));

    private static IEnumerable<(string Pattern, string Text)> RequestedByLines(string? body, IReadOnlyList<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(body))
            yield break;
        foreach (var pattern in patterns)
        {
            Regex regex;
            try
            {
                regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException)
            {
                continue;
            }

            MatchCollection matches;
            try
            {
                matches = regex.Matches(body);
                _ = matches.Count;
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            foreach (Match match in matches)
                if (match.Groups.Count > 1 && match.Groups[1].Success && match.Groups[1].Value.Trim() is { Length: > 0 } text)
                    yield return (match.Value[..(match.Groups[1].Index - match.Index)], text);
        }
    }

    private static Regex Glob(string glob) =>
        new("^" + Regex.Escape(glob.Trim().TrimStart('@')).Replace(@"\*", ".*", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string Abbrev(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..199] + "…";
    }

    private static string Normal(string text) => Regex.Replace(text.Trim(), @"\s+", " ").ToLowerInvariant();

    /// <summary>The people and logins the resolution maps names and emails to, and what it leaves out.</summary>
    private sealed class Directory
    {
        private readonly Input _input;
        private readonly Dictionary<string, Person> _byLogin = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Person> _byEmail = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Person> _byName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

        public Directory(Input input)
        {
            _input = input;
            foreach (var person in input.Directory.Where(p => p.Login.Length > 0))
            {
                _byLogin.TryAdd(person.Login, person);
                _known.Add(person.Login);
                if (person.Email is { Length: > 0 } email)
                    _byEmail.TryAdd(email.Trim(), person);
                // A display name two people share names neither.
                if (person.DisplayName is { Length: > 0 } name && !_byName.TryAdd(Normal(name), person))
                    _byName[Normal(name)] = person with { Login = "" };
            }

            foreach (var login in input.KnownLogins)
                _known.Add(login);
        }

        public bool Known(string login) => _known.Contains(login.Trim().TrimStart('@'));

        public string Canonical(string login)
        {
            var bare = login.Trim().TrimStart('@');
            return _byLogin.TryGetValue(bare, out var person) ? person.Login : bare;
        }

        public string? DisplayName(string login) => _byLogin.TryGetValue(login, out var person) ? person.DisplayName : null;

        /// <summary>The opening account, a service account, or an AI tool's or the host's identity (by login, email or name).</summary>
        public bool Excluded(string? login, string? email, string? name)
        {
            var bare = login?.Trim().TrimStart('@');
            if (bare is { Length: > 0 } && (string.Equals(bare, _input.OpenedBy.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase)
                    || Matches(bare, _input.ServiceAccounts) || Matches(bare, _input.IgnoreIdentities)))
                return true;
            if (email is { Length: > 0 } && Matches(email, _input.IgnoreIdentities))
                return true;
            if (name is { Length: > 0 } && (Matches(Normal(name), _input.IgnoreIdentities)
                    || string.Equals(name.Trim(), _input.OpenedBy, StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        /// <summary>
        /// A <c>Requested by:</c> text: the longest run of its first words that is a known display name or login, else an <c>@login</c> at
        /// its start (not a capitalised word followed by another, which reads as an unknown display name).
        /// </summary>
        public string? FromMention(string text)
        {
            var mention = text.TrimStart().StartsWith('@');
            var words = text.Trim().TrimStart('@').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var n = Math.Min(4, words.Length); n >= 1; n--)
            {
                var phrase = string.Join(' ', words.Take(n)).TrimEnd('.', ',', ';', ':', '!', ')', '"', '\'');
                if (_byName.TryGetValue(Normal(phrase), out var person) && person.Login.Length > 0)
                    return person.Login;
                if (n == 1 && Known(phrase))
                    return phrase;
            }

            if (!mention || words.Length == 0)
                return null;
            var token = words[0].TrimEnd('.', ',', ';', ':', '!', ')', '"', '\'');
            var punctuated = token.Length < words[0].Length;
            var readsAsName = !punctuated && words.Length > 1 && char.IsUpper(token[0]) && char.IsUpper(words[1][0]);
            return LoginSyntax.IsMatch(token) && !readsAsName ? token : null;
        }

        /// <summary>
        /// A git identity: the host account when it gives one, else the email (the directory's, GitHub's noreply form, or a
        /// <c>first.last@</c> / <c>first-last@</c> local part that is a known login), else the name as a display name or a known login.
        /// </summary>
        public string? FromIdentity(string? name, string? email, string? login)
        {
            if (login is { Length: > 0 })
                return login;
            if (email is { Length: > 0 })
            {
                var trimmed = email.Trim();
                if (_byEmail.TryGetValue(trimmed, out var person))
                    return person.Login;
                if (NoReplyEmail.Match(trimmed) is { Success: true } noReply)
                    return noReply.Groups["login"].Value;
                var local = trimmed.Split('@')[0];
                foreach (var form in new[] { local, local.Replace('.', '-'), local.Replace('_', '-') })
                    if (Known(form))
                        return Canonical(form);
            }

            if (name is { Length: > 0 })
            {
                if (_byName.TryGetValue(Normal(name), out var person) && person.Login.Length > 0)
                    return person.Login;
                if (Known(name.Trim()))
                    return Canonical(name);
            }

            return null;
        }
    }
}

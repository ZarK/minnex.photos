using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.User.Client;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Names to suggest when adding people, and birthdays, other names, addresses and workplaces for the people who lack them,
/// read from Minnex Contacts over its API (<c>GET /api/v1/people?q=</c> and <c>GET /api/v1/people/&lt;id&gt;</c>).
/// <paramref name="link"/> is the way to Contacts, or null when this engine has none. Contacts that does not run is not
/// configured: nothing is suggested. Contacts that answers late or wrongly is an exception, which the caller says as unavailable.
/// <paramref name="limit"/> stands in for the time a caller waits for each kind of call, and <paramref name="mostKept"/> for
/// the most lookups kept, which tests shorten.
/// </summary>
internal sealed class ContactsClient(ContactsLink? link, TimeSpan? limit = null, int mostKept = 5000)
{
  private readonly SemaphoreSlim slots = new(4);
  private readonly SemaphoreSlim lookups = new(4);
  private readonly object gate = new();
  private readonly Dictionary<string, Kept> kept = new(StringComparer.Ordinal);
  private KeptAnswer? birthdays;

  internal sealed record Contact(ContactRef ContactRef, string Name);
  internal sealed record SearchResult(bool Configured, Contact[] Contacts);

  internal sealed record BirthdayContact(ContactRef ContactRef, string Name, string Birthday);

  /// <param name="Pending">The lookups not done yet: the ones over <see cref="MostLookups"/>, and the ones still running at the deadline. Asked again, they are done.</param>
  internal sealed record BirthdaysResult(bool Configured, BirthdayContact[] Contacts, int Pending = 0);

  internal sealed record CardAddress(string Kind, string Street, string Postcode, string Town, string Region, string Country);
  internal sealed record CardOrganization(string Name, string? Title);
  internal sealed record Card(ContactRef ContactRef, string Name, string? Birthday, string[] Nicknames, CardAddress[] Addresses, CardOrganization[] Organizations);
  internal sealed record CardsResult(bool Configured, Card[] Cards);

  /// <summary>The most names one search answers, and the most cards one name finds.</summary>
  public const int Most = 8;

  /// <summary>The most lookups one answer of birthdays starts or waits for; the others are looked up when it is asked again.</summary>
  public const int MostLookups = 200;

  /// <summary>How many persons a search lists in Contacts: more than it answers, since those that are no person's name are left out.</summary>
  private const int SearchListed = Most * 3;

  /// <summary>How many persons a name lists in Contacts, to find among them the cards with every word of it.</summary>
  private const int CardListed = 40;

  /// <summary>The longest a name, nickname or address part of a card may be; a longer one is left out.</summary>
  private const int LongestText = 200;

  /// <summary>How long what a lookup found is kept, so that a page of offers does not ask Contacts again at once.</summary>
  private static readonly TimeSpan KeepCards = TimeSpan.FromSeconds(60);

  /// <summary>How long a lookup that found nothing, or failed, is kept: a contact added a moment later is found soon.</summary>
  private static readonly TimeSpan KeepNothing = TimeSpan.FromSeconds(15);

  private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(6);
  private static readonly TimeSpan CardsTime = TimeSpan.FromSeconds(8);
  private static readonly TimeSpan BirthdaysTime = TimeSpan.FromSeconds(15);

  /// <summary>A display name Contacts made from an e-mail address, a phone number, or nothing: no person's name.</summary>
  private static readonly Regex NoName = new(@"^(?:no name|[^\s@]+@[^\s@]+|(?=(?:\D*\d){3})[+\d\s().\-/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

  /// <summary>
  /// A lookup and what it found: kept while it runs, then until <see cref="Until"/>. <see cref="Used"/> is when it was
  /// last asked for: the ones asked for longest ago go first when too many are kept.
  /// </summary>
  private sealed class Kept
  {
    public Task<Card[]> Cards { get; set; } = null!;
    public DateTime Until { get; set; } = DateTime.MaxValue;
    public DateTime Used { get; set; }
  }

  private sealed class KeptAnswer(string asked)
  {
    public string Asked { get; } = asked;
    public Task<BirthdaysResult> Answer { get; set; } = null!;
    public DateTime Until { get; set; } = DateTime.MaxValue;
  }

  /// <summary>Contacts of persons whose name has the words typed, each word as the start of one of the name's, best first.</summary>
  public async Task<SearchResult> Search(string query, CancellationToken cancellation)
  {
    if (link is null) return new(false, []);
    var typed = ContactBirthdays.Words(query);
    try
    {
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
      deadline.CancelAfter(limit ?? SearchTime);
      var contacts = await link.CallAsync(async api => (await ListAsync(api, query, SearchListed, deadline.Token))
          .Where(person => ContactBirthdays.Words(person.Name) is var words && typed.All(word => words.Any(part => part.StartsWith(word, StringComparison.Ordinal))))
          .Take(Most)
          .Select(person => new Contact(person.Ref, person.Name))
          .ToArray(), deadline.Token);
      return new(true, contacts);
    }
    catch (ContactsAbsentException) { return new(false, []); }
  }

  /// <summary>The cards whose name has every word of <paramref name="name"/>, with only what minnex can use of them.</summary>
  public Task<CardsResult> Cards(string name, CancellationToken cancellation) =>
      CardsOf(ContactBirthdays.Key(name) is { } key ? [("name:" + key, token => ByName(name, token))] : [], cancellation);

  /// <summary>The cards of the persons in Contacts that people were linked to, read by their reference.</summary>
  public Task<CardsResult> LinkedCards(IEnumerable<ContactRef> linked, CancellationToken cancellation) =>
      CardsOf(linked.Where(IsContactsPerson).Distinct().Select(contactRef => ("ref:" + contactRef.Key, (Func<CancellationToken, Task<Card[]>>)(token => ByRef(contactRef, token)))).ToList(), cancellation);

  private async Task<CardsResult> CardsOf(IReadOnlyList<(string Key, Func<CancellationToken, Task<Card[]>> Fetch)> asks, CancellationToken cancellation)
  {
    if (link is null) return new(false, []);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(limit ?? CardsTime);
    try
    {
      await link.CallAsync(_ => Task.FromResult(0), deadline.Token);
      Task<Card[]>[] running;
      lock (gate)
      {
        running = asks.Select(ask => Known(ask.Key) ?? Start(ask.Key, ask.Fetch)).ToArray();
      }

      return new(true, (await Task.WhenAll(running).WaitAsync(deadline.Token)).SelectMany(cards => cards).ToArray());
    }
    catch (ContactsAbsentException) { return new(false, []); }
  }

  /// <summary>
  /// The contacts with a birthday whose name has the words of one of <paramref name="names"/> (the names of the people
  /// who lack one), and those of the persons <paramref name="linked"/> names. Contacts has no list of birthdays, so each
  /// is looked up for itself, a few at a time, and what a lookup found is kept for a minute. One answer starts at most
  /// <see cref="MostLookups"/> of them; at its deadline it answers with what came, and the lookups still running are kept
  /// when they end. Callers that ask the same at once share one answer, which is kept for a minute when it is whole.
  /// The work grows with the people who lack a birthday, never with the whole address book.
  /// </summary>
  public async Task<BirthdaysResult> Birthdays(IEnumerable<string> names, IEnumerable<ContactRef> linked, CancellationToken cancellation)
  {
    if (link is null) return new(false, []);
    var asks = names
        .Select(name => (Key: ContactBirthdays.Key(name), Name: name))
        .Where(ask => ask.Key is not null)
        .DistinctBy(ask => ask.Key)
        .Select(ask => ("name:" + ask.Key, (Func<CancellationToken, Task<Card[]>>)(token => ByName(ask.Name, token))))
        .Concat(linked.Where(IsContactsPerson).Distinct().Select(contactRef => ("ref:" + contactRef.Key, (Func<CancellationToken, Task<Card[]>>)(token => ByRef(contactRef, token)))))
        .ToList();
    var asked = string.Join('\n', asks.Select(ask => ask.Item1));
    Task<BirthdaysResult> answer;
    lock (gate)
    {
      if (birthdays is { } last && last.Asked == asked && last.Until > DateTime.UtcNow)
      {
        answer = last.Answer;
      }
      else
      {
        var next = new KeptAnswer(asked);
        next.Answer = AnswerAsync(next, asks);
        birthdays = next;
        answer = next.Answer;
      }
    }

    return await answer.WaitAsync(cancellation);
  }

  private async Task<BirthdaysResult> AnswerAsync(KeptAnswer keeping, IReadOnlyList<(string Key, Func<CancellationToken, Task<Card[]>> Fetch)> asks)
  {
    await Task.Yield();
    var answer = new BirthdaysResult(false, []);
    try
    {
      answer = await BirthdaysAsync(asks);
      return answer;
    }
    finally
    {
      lock (gate)
      {
        keeping.Until = answer is { Configured: true, Pending: 0 } ? DateTime.UtcNow + KeepCards : DateTime.MinValue;
      }
    }
  }

  private async Task<BirthdaysResult> BirthdaysAsync(IReadOnlyList<(string Key, Func<CancellationToken, Task<Card[]>> Fetch)> asks)
  {
    using var deadline = new CancellationTokenSource(limit ?? BirthdaysTime);
    try
    {
      await link!.CallAsync(_ => Task.FromResult(0), deadline.Token);
    }
    catch (ContactsAbsentException)
    {
      return new(false, []);
    }

    var waiting = new List<Task<Card[]>>();
    var pending = 0;
    var budget = MostLookups;
    lock (gate)
    {
      foreach (var (key, fetch) in asks)
      {
        if (Known(key) is { } known)
        {
          waiting.Add(known);
          budget -= known.IsCompleted ? 0 : 1;
        }
        else if (budget-- > 0)
        {
          waiting.Add(Start(key, fetch));
        }
        else
        {
          pending++;
        }
      }
    }

    try
    {
      await Task.WhenAll(waiting).WaitAsync(deadline.Token);
    }
    catch (Exception)
    {
      // A lookup that failed is left out, and one still running is kept when it ends: each is read below.
    }

    var found = new Dictionary<string, BirthdayContact>(StringComparer.Ordinal);
    var reached = false;
    var absent = false;
    foreach (var lookup in waiting)
    {
      if (!lookup.IsCompleted)
      {
        pending++;
      }
      else if (lookup.IsCompletedSuccessfully)
      {
        reached = true;
        foreach (var card in lookup.Result.Where(card => card.Birthday is not null))
        {
          found[card.ContactRef.Key] = new BirthdayContact(card.ContactRef, card.Name, card.Birthday!);
        }
      }
      else
      {
        absent |= lookup.Exception?.InnerException is ContactsAbsentException;
      }
    }

    return absent && !reached
        ? new(false, [])
        : new(true, found.Values.OrderBy(contact => contact.ContactRef.Key, StringComparer.Ordinal).ToArray(), pending);
  }

  /// <summary>The lookup kept for a key while it runs or is fresh; null otherwise. Under <see cref="gate"/>.</summary>
  private Task<Card[]>? Known(string key)
  {
    var now = DateTime.UtcNow;
    if (!kept.TryGetValue(key, out var known) || known.Until <= now) return null;
    known.Used = now;
    return known.Cards;
  }

  /// <summary>Starts a lookup, kept under its key. Under <see cref="gate"/>.</summary>
  private Task<Card[]> Start(string key, Func<CancellationToken, Task<Card[]>> fetch)
  {
    var now = DateTime.UtcNow;
    var entry = new Kept { Used = now };
    kept[key] = entry;
    entry.Cards = RunAsync(entry, fetch);
    Trim(now);
    return entry.Cards;
  }

  /// <summary>
  /// A lookup, a few at a time, with the time of one card read from its start. It belongs to no caller, so a caller
  /// that leaves or reaches its deadline leaves it running for the next one.
  /// </summary>
  private async Task<Card[]> RunAsync(Kept entry, Func<CancellationToken, Task<Card[]>> fetch)
  {
    await Task.Yield();
    await lookups.WaitAsync().ConfigureAwait(false);
    try
    {
      using var time = new CancellationTokenSource(CardsTime);
      var cards = await fetch(time.Token).ConfigureAwait(false);
      Keep(entry, cards.Length > 0 ? KeepCards : KeepNothing);
      return cards;
    }
    catch (ContactsAbsentException)
    {
      // Contacts that does not run is asked again at once when it is started.
      Keep(entry, TimeSpan.Zero);
      throw;
    }
    catch (Exception)
    {
      Keep(entry, KeepNothing);
      throw;
    }
    finally
    {
      lookups.Release();
    }
  }

  private void Keep(Kept entry, TimeSpan time)
  {
    lock (gate)
    {
      entry.Until = DateTime.UtcNow + time;
    }
  }

  /// <summary>
  /// Keeps at most <c>mostKept</c> lookups: those past their time go first, then those asked for longest ago. A running
  /// lookup and one asked for by the answer being made now are kept. Under <see cref="gate"/>.
  /// </summary>
  private void Trim(DateTime now)
  {
    if (kept.Count <= mostKept) return;
    foreach (var key in kept.Where(pair => pair.Value.Cards.IsCompleted && pair.Value.Until <= now).Select(pair => pair.Key).ToList())
    {
      kept.Remove(key);
    }

    var over = kept.Count - mostKept * 9 / 10;
    if (kept.Count <= mostKept || over <= 0) return;
    foreach (var key in kept.Where(pair => pair.Value.Cards.IsCompleted).OrderBy(pair => pair.Value.Used).Take(over).Select(pair => pair.Key).ToList())
    {
      kept.Remove(key);
    }
  }

  private static bool IsContactsPerson(ContactRef contactRef) => contactRef is { App: "contacts", Kind: "person" };

  private sealed record Listed(ContactRef Ref, string Name);

  private async Task<JsonNode> GetAsync(ContactsApi api, string path, CancellationToken token)
  {
    await slots.WaitAsync(token);
    try
    {
      return await api.SendAsync(HttpMethod.Get, path, null, token) ?? throw new InvalidDataException("Contacts answered with nothing.");
    }
    finally { slots.Release(); }
  }

  /// <summary>
  /// The first page of persons for a search text, as Contacts lists them: reference and display name. An organisation, and
  /// a person whose display name is too long, an e-mail address, a phone number or no name, is left out.
  /// </summary>
  private async Task<List<Listed>> ListAsync(ContactsApi api, string query, int most, CancellationToken token)
  {
    var answer = await GetAsync(api, $"/api/v1/people?q={Uri.EscapeDataString(query)}&limit={most}", token);
    var items = answer["items"] as JsonArray ?? throw new InvalidDataException("Invalid contact names.");
    var listed = new List<Listed>();
    foreach (var item in items)
    {
      if (PersonRef(item?["ref"]) is not { } reference) throw new InvalidDataException("Invalid contact names.");
      if (item?["kind"] is JsonValue kind && kind.TryGetValue<string>(out var kindText) && kindText != "person") continue;
      if (Text(item?["displayName"]) is { } name && !NoName.IsMatch(name)) listed.Add(new Listed(reference, name));
    }

    return listed;
  }

  /// <summary>One person's detail; null when Contacts no longer has them.</summary>
  private async Task<JsonNode?> DetailAsync(ContactsApi api, ContactRef reference, CancellationToken token)
  {
    try
    {
      return await GetAsync(api, $"/api/v1/people/{Uri.EscapeDataString(reference.Id)}", token);
    }
    catch (HubApiException ex) when (ex.Status == 404)
    {
      return null;
    }
  }

  /// <summary>The cards of a name: the persons Contacts lists for it whose name has every word of it, in any order.</summary>
  private Task<Card[]> ByName(string name, CancellationToken token) => link!.CallAsync(async api =>
  {
    var words = ContactBirthdays.Words(name);
    var matches = (await ListAsync(api, name, CardListed, token))
        .Where(person => words.IsSubsetOf(ContactBirthdays.Words(person.Name)))
        .Take(Most)
        .ToList();
    var cards = new List<Card>();
    foreach (var person in matches)
    {
      if (await DetailAsync(api, person.Ref, token) is { } detail)
      {
        cards.Add(CardOf(person.Ref, person.Name, detail));
      }
    }

    return cards.ToArray();
  }, token);

  /// <summary>The card of a person in Contacts by their reference; none when Contacts no longer has them.</summary>
  private Task<Card[]> ByRef(ContactRef reference, CancellationToken token) => link!.CallAsync<Card[]>(async api =>
      await DetailAsync(api, reference, token) is { } detail ? [CardOf(reference, Text(detail["displayName"]) ?? string.Empty, detail)] : [], token);

  private static ContactRef? PersonRef(JsonNode? node) =>
      ContactRef.FromJson(node) is { App: "contacts", Kind: "person" } reference ? reference : null;

  /// <summary>A text of at most <see cref="LongestText"/> characters, trimmed; null for none or a longer one.</summary>
  private static string? Text(JsonNode? node) =>
      node is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 and <= LongestText } trimmed ? trimmed : null;

  /// <summary>The texts a field's values hold, whether each value is one text or a list of them (an organisation and its unit).</summary>
  private static IEnumerable<string> Strings(JsonNode? values) =>
      (values as JsonArray ?? []).SelectMany(value => value is JsonArray inner ? inner.ToList() : [value]).Select(Text).OfType<string>();

  /// <summary>
  /// What minnex can use of a person as <c>contacts.people.get</c> gives them: the birthday as a life date, the nicknames,
  /// the postal addresses with the first type they have, and the organisations with the title held at the same place in
  /// the list. A field a correction left out is not read.
  /// </summary>
  private static Card CardOf(ContactRef reference, string name, JsonNode detail)
  {
    var fields = (detail["fields"] as JsonArray ?? []).OfType<JsonObject>()
        .Where(field => field["excluded"]?.GetValueKind() != JsonValueKind.True)
        .ToList();
    IEnumerable<JsonObject> Of(string kind, string? fieldName = null) =>
        fields.Where(field => Text(field["kind"]) == kind && (fieldName is null || Text(field["name"]) == fieldName));

    string? birthday = null;
    if (Of("birthday").FirstOrDefault() is { } day)
    {
      birthday = ContactBirthdays.Normalize(Strings(day["values"]).FirstOrDefault(), Text(day["params"]?["x-apple-omit-year"]));
    }

    var addresses = new List<CardAddress>();
    foreach (var field in Of("address"))
    {
      var part = (field["values"] as JsonArray)?.FirstOrDefault() as JsonArray ?? [];
      string At(int index) => index < part.Count ? Text(part[index]) ?? string.Empty : string.Empty;
      var kind = Text(field["label"])?.Split(',')[0].Trim().ToLowerInvariant();
      var address = new CardAddress(string.IsNullOrEmpty(kind) ? "other" : kind, At(2), At(5), At(3), At(4), At(6));
      if (address.Street.Length > 0 || address.Town.Length > 0) addresses.Add(address);
    }

    var organisations = Of("organization").Select(field => Strings(field["values"]).FirstOrDefault()).ToList();
    var titles = Of("title", "title").Select(field => Strings(field["values"]).FirstOrDefault()).ToList();
    return new Card(
        reference,
        name,
        birthday,
        Of("nickname").SelectMany(field => Strings(field["values"])).Distinct(StringComparer.Ordinal).Take(Most).ToArray(),
        addresses.Take(Most).ToArray(),
        organisations.Select((org, index) => (Name: org, Title: titles.ElementAtOrDefault(index))).Where(pair => pair.Name is not null)
            .Select(pair => new CardOrganization(pair.Name!, pair.Title)).Take(Most).ToArray());
  }
}

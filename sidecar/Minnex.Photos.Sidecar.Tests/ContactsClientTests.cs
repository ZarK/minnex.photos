using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// The names, birthdays and cards Photos suggests from Minnex Contacts, against a Contacts that is a local server with an
/// app record: a search, a card read from a person's fields, birthdays looked up by name and kept for a minute, Contacts
/// that does not run (nothing is suggested), and Contacts that answers late or wrongly (unavailable).
/// </summary>
internal static class ContactsClientTests
{
  public static async Task RunAsync()
  {
    await SearchesByNameAsync();
    await ReadsACardFromThePersonsFieldsAsync();
    await ReadsALinkedPersonsCardByTheLinkAsync();
    await LooksBirthdaysUpByNameAndKeepsThemAMinuteAsync();
    await BirthdaysLeaveOutANameThatFailsAndAPersonThatIsGoneAsync();
    await BirthdaysAnswerWhatCameAtTheDeadlineAsync();
    await BirthdaysLookAtMostTwoHundredUpAtOnceAsync();
    await CallersAskingTheSameShareOneLookupAsync();
    await KeepsTheLookupsAskedForLastAsync();
    await SuggestsNothingWhileContactsDoesNotRunAsync();
    await AnUnreadableAppRecordIsNoContactsAsync();
    await ANewTokenIsReadAgainOnceAsync();
    await SaysUnavailableForALateOrWrongAnswerAsync();
    BirthdaysAreLifeDates();
    Suggestions();
    CardOffers();
    Console.WriteLine("Contacts client tests passed.");
  }

  private static async Task SearchesByNameAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_a1", "Alice Example");
    contacts.Add("person_a2", "Alicia Other");
    contacts.Add("person_b1", "Bob Example");
    // Contacts also finds a person by an e-mail address or another name; a name without the typed words is no suggestion.
    contacts.Add(new FakePerson("person_b2", "Bob Other") { AlsoFound = "Alice" });
    contacts.Add("person_mail", "alice@example.com");
    contacts.Add("person_phone", "+47 123 45 678");
    contacts.Add(new FakePerson("person_org", "Alice Shipping") { Kind = "organization" });
    contacts.Add("person_long", "Alice " + new string('x', 200));
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var answer = await client.Search("Alic", default);
    Require(answer.Configured && answer.Contacts.Select(contact => contact.Name).SequenceEqual(["Alice Example", "Alicia Other"]),
        "The names of persons with the typed words reach the caller; an e-mail address, an organisation, a name found by something else and a name too long to use do not: " + string.Join(", ", answer.Contacts.Select(contact => contact.Name)));
    Require(answer.Contacts[0].ContactRef == new ContactRef("contacts", "person", "person_a1"), "Each name carries the reference to its person in Contacts.");
    Require(contacts.Queries.Single() == "q=Alic&limit=24", "Contacts is asked for a few more names than are answered, since some are left out: " + contacts.Queries.Single());
    Require(contacts.TokensSeen.All(token => token == "token-of-the-fake-contacts"), "Every call carries the token of Contacts' own token file.");
    Require((await client.Search("Zed", default)).Contacts.Length == 0, "A name no one has gives an empty answer, still configured.");
    Require((await client.Search("+47 123", default)).Contacts.Length == 0, "A phone number is no person's name.");
    Require((await client.Search("ample alice", default)).Contacts.Length == 0 && (await client.Search("exa ali", default)).Contacts.Single().Name == "Alice Example",
        "Every typed word starts a word of the name, in any order.");
  }

  private static async Task ReadsACardFromThePersonsFieldsAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Smith, Ann", Field("birthday", "bday", ["1604-12-12"], new JsonObject { ["x-apple-omit-year"] = "1604" }),
        Field("nickname", "nickname", ["Annie", "Granny"]),
        Field("nickname", "nickname", ["Secret"], excluded: true),
        Field("address", "adr", [new JsonArray("", "", "Storgata 5", "Oslo", "", "0155", "Norway")], label: "home, pref"),
        Field("address", "adr", [new JsonArray("", "Suite 2", "Kontorgata 1", "Bergen", "Vestland", "5003", "Norway")], label: "work"),
        Field("address", "adr", [new JsonArray("", "", "", "", "", "0001", "Norway")]),
        Field("address", "adr", [new JsonArray("", "", "Hyttevegen 2", "Geilo", "", "3580", "Norway")]),
        Field("organization", "org", [new JsonArray("Acme", "Sales")]),
        Field("organization", "org", ["Old Firm"]),
        Field("title", "title", ["Chef"]),
        Field("title", "role", ["Cook"]),
        Field("phone", "tel", ["123"]));
    contacts.Add("person_ann2", "Ann Smithers", Field("birthday", "bday", ["1999-01-01"]));
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var found = await client.Cards("Ann Smith", default);
    Require(found.Configured && found.Cards.Length == 1, "Only the card whose name has every word is the person's: " + found.Cards.Length);
    var card = found.Cards[0];
    Require(card.ContactRef.Id == "person_ann" && card.Name == "Smith, Ann", "The card has the person's reference and display name.");
    Require(card.Birthday == "--12-12", "Apple's year 1604 is no birth year: the day stays without one.");
    Require(card.Nicknames.SequenceEqual(["Annie", "Granny"]), "The nicknames are read, and a field a correction left out is not.");
    Require(card.Addresses.Select(address => $"{address.Kind}:{address.Street}:{address.Town}:{address.Postcode}").SequenceEqual(["home:Storgata 5:Oslo:0155", "work:Kontorgata 1:Bergen:5003", "other:Hyttevegen 2:Geilo:3580"]),
        "Addresses have the first type they have, or other; one without street and town is left out: " + string.Join(", ", card.Addresses.Select(address => address.Kind + ":" + address.Street)));
    Require(card.Organizations.Select(org => $"{org.Name}|{org.Title}").SequenceEqual(["Acme|Chef", "Old Firm|"]), "An organisation is its first part, with the title held at the same place in the list; a role is no title.");

    contacts.Delay = TimeSpan.Zero;
    var again = await client.Cards("ann smith", default);
    Require(again.Cards.Length == 1 && contacts.Asked("list") == 1, "Cards found for a name are kept for a minute, whatever the case.");
    Require(contacts.Paths.Any(path => path == "/api/v1/people/person_ann"), "A person is read with GET /api/v1/people/<id>.");
    Require(contacts.Queries.All(query => query.EndsWith("&limit=40", StringComparison.Ordinal)), "A name lists enough persons to find its cards among those that start like it.");
  }

  /// <summary>A person linked to a contact has that contact's card, read by the link without a search; a contact that is gone has none.</summary>
  private static async Task ReadsALinkedPersonsCardByTheLinkAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Ann Smith", Field("birthday", "bday", ["1980-03-12"]));
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var found = await client.LinkedCards([ContactRef.Person("person_ann"), ContactRef.Person("person_gone"), new ContactRef("health", "athlete", "a1")], default);
    Require(found.Configured && found.Cards.Single() is { Name: "Ann Smith", Birthday: "1980-03-12" } card && card.ContactRef == ContactRef.Person("person_ann"),
        "The linked contact's card is read; one Contacts no longer has is none, and a record of another app is not asked for.");
    Require(contacts.Asked("list") == 0 && contacts.Paths.Count(path => path.StartsWith("/api/v1/people/", StringComparison.Ordinal)) == 2, "A link is read by its reference, never searched by name.");
    var birthdays = await client.Birthdays([], [ContactRef.Person("person_ann")], default);
    Require(birthdays.Contacts.Single().ContactRef == ContactRef.Person("person_ann") && contacts.Paths.Count == 2, "Birthdays read a linked contact by the link, and the card read a moment ago is kept.");
  }

  private static async Task LooksBirthdaysUpByNameAndKeepsThemAMinuteAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Ann Smith", Field("birthday", "bday", ["1980-03-12T00:00:00Z"]));
    contacts.Add("person_bo", "Bo Year", Field("birthday", "bday", ["--02-29"]));
    contacts.Add("person_cy", "Cy NoDay", Field("nickname", "nickname", ["Cyc"]));
    contacts.Add("person_odd", "Dan Odd", Field("birthday", "bday", ["12 March"]));
    contacts.Add("person_ann2", "Ann Smithers", Field("birthday", "bday", ["1999-01-01"]));
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var names = new[] { "Ann Smith", "Smith, Ann", "Bo Year", "Cy NoDay", "Dan Odd", "Eva", "Nobody Here" };
    var birthdays = await client.Birthdays(names, [], default);
    Require(birthdays.Configured && birthdays.Contacts.Select(contact => $"{contact.Name}|{contact.Birthday}").SequenceEqual(["Ann Smith|1980-03-12", "Bo Year|--02-29"]),
        "The birthdays of the contacts that have one reach the caller as life dates: " + string.Join(", ", birthdays.Contacts.Select(contact => contact.Name + "|" + contact.Birthday)));
    Require(birthdays.Contacts[0].ContactRef == ContactRef.Person("person_ann"), "Each birthday names its contact's reference.");
    Require(contacts.Asked("list") == 5, "Each name is looked up once, in any word order; a name of one word is not looked up: " + contacts.Asked("list"));
    Require(contacts.Queries.All(query => query.EndsWith("&limit=40", StringComparison.Ordinal)), "A lookup lists a small page, never the whole address book.");

    var before = contacts.Asked("list") + contacts.Asked("get");
    Require((await client.Birthdays(names, [], default)).Contacts.Length == 2 && contacts.Asked("list") + contacts.Asked("get") == before, "A second page of offers within the minute does not ask Contacts again.");
    Require((await client.Birthdays([], [], default)).Contacts.Length == 0, "Nobody to look up gives nobody.");
    Require(!(await new ContactsClient(null).Birthdays(names, [], default)).Configured, "An engine without a way to Contacts has none.");
  }

  /// <summary>A name whose lookup fails, and a person Contacts lists but no longer has, are left out; the others are answered.</summary>
  private static async Task BirthdaysLeaveOutANameThatFailsAndAPersonThatIsGoneAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Ann Smith", Field("birthday", "bday", ["1980-03-12"]));
    contacts.Add(new FakePerson("person_ann2", "Ann Smith", Field("birthday", "bday", ["1981-01-01"])) { Gone = true });
    contacts.Add("person_bo", "Bo Year", Field("birthday", "bday", ["1990-05-06"]));
    contacts.FailingQuery = "Bo";
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var birthdays = await client.Birthdays(["Ann Smith", "Bo Year"], [], default);
    Require(birthdays is { Configured: true, Pending: 0 } && birthdays.Contacts.Select(contact => contact.ContactRef.Id).SequenceEqual(["person_ann"]),
        "A name that fails and a person that is gone are left out, and what the others found is answered: " + string.Join(", ", birthdays.Contacts.Select(contact => contact.ContactRef.Id)));
    contacts.FailingQuery = null;
    var lists = contacts.Asked("list");
    await client.Birthdays(["Bo Year"], [], default);
    Require(contacts.Asked("list") == lists, "A failed lookup is kept a little while too, so a page opened again does not ask at once.");
  }

  /// <summary>
  /// At the deadline the answer has what came, and says how many lookups are not done; those keep running, and the next
  /// answer has them without asking Contacts again.
  /// </summary>
  private static async Task BirthdaysAnswerWhatCameAtTheDeadlineAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Ann Smith", Field("birthday", "bday", ["1980-03-12"]));
    contacts.Add("person_bo", "Bo Year", Field("birthday", "bday", ["1990-05-06"]));
    var boReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var boRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    contacts.HoldQuery = ("Bo", boReceived, boRelease);
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link, TimeSpan.FromSeconds(1));

    var first = await client.Birthdays(["Ann Smith", "Bo Year"], [], default);
    Require(first is { Configured: true, Pending: 1 } && first.Contacts.Single().ContactRef.Id == "person_ann", "The answer at the deadline has what came and says one lookup is not done.");
    await boReceived.Task.WaitAsync(TestWait.Limit);
    var lists = contacts.Asked("list");
    boRelease.TrySetResult();
    var second = await client.Birthdays(["Ann Smith", "Bo Year"], [], default);
    Require(second is { Pending: 0 } && second.Contacts.Select(contact => contact.ContactRef.Id).SequenceEqual(["person_ann", "person_bo"]) && contacts.Asked("list") == lists,
        "The lookup that ran past the deadline was kept, and asked again the answer is whole without asking Contacts.");
  }

  /// <summary>One answer starts at most two hundred lookups; the rest are started when it is asked again.</summary>
  private static async Task BirthdaysLookAtMostTwoHundredUpAtOnceAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);
    var names = Enumerable.Range(0, ContactsClient.MostLookups + 5).Select(index => $"Person Number{index}").ToArray();

    var first = await client.Birthdays(names, [], default);
    Require(first.Pending == 5 && contacts.Asked("list") == ContactsClient.MostLookups, $"Two hundred names are looked up, five wait: {first.Pending} pending, {contacts.Asked("list")} asked.");
    var second = await client.Birthdays(names, [], default);
    Require(second.Pending == 0 && contacts.Asked("list") == ContactsClient.MostLookups + 5, "Asked again, the five are looked up and the others are kept.");
  }

  /// <summary>Callers that ask the same at once share one lookup, and one answer of birthdays.</summary>
  private static async Task CallersAskingTheSameShareOneLookupAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_ann", "Ann Smith", Field("birthday", "bday", ["1980-03-12"]));
    contacts.Delay = TimeSpan.FromMilliseconds(200);
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);

    var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.Birthdays(["Ann Smith"], [], default)));
    Require(answers.All(answer => answer.Contacts.Length == 1) && contacts.Asked("list") == 1 && contacts.Asked("get") == 1, $"Five pages opened at once ask Contacts once: {contacts.Asked("list")} lists, {contacts.Asked("get")} reads.");
    var cards = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.Cards("Smith Ann", default)));
    Require(cards.All(found => found.Cards.Length == 1) && contacts.Asked("list") == 1, "A card asked for while its name was looked up a moment ago is kept.");
    var other = new ContactsClient(link);
    var cardsAtOnce = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => other.Cards("Ann Smith", default)));
    Require(cardsAtOnce.All(found => found.Cards.Length == 1) && contacts.Asked("list") == 2, "Cards asked for at once share one lookup.");
  }

  /// <summary>Too many kept lookups make room by those asked for longest ago; the ones of the answer being made stay.</summary>
  private static async Task KeepsTheLookupsAskedForLastAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link, mostKept: 4);
    foreach (var index in Enumerable.Range(0, 4))
    {
      await client.Cards($"Person Number{index}", default);
    }

    await client.Cards("Person Number4", default);
    var lists = contacts.Asked("list");
    await client.Birthdays(["Person Number2", "Person Number3", "Person Number4"], [], default);
    Require(contacts.Asked("list") == lists, "The lookups asked for last are kept when room is made.");
    await client.Cards("Person Number0", default);
    Require(contacts.Asked("list") == lists + 1, "The one asked for longest ago made room.");
  }

  private static async Task SuggestsNothingWhileContactsDoesNotRunAsync()
  {
    using var folder = new TempFolder();
    using var empty = new ContactsLink(Path.Combine(folder.Path, "no-apps"));
    var client = new ContactsClient(empty);
    Require(!(await client.Search("Alice", default)).Configured, "Without an app record Contacts is not configured, and the library works without it.");
    Require(!(await client.Cards("Ann Smith", default)).Configured, "No cards are read.");
    Require(!(await client.Birthdays(["Ann Smith"], [], default)).Configured, "No birthdays are read.");

    var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_a1", "Alice Example");
    using var link = new ContactsLink(contacts.Apps);
    Require((await new ContactsClient(link).Search("Alice", default)).Configured, "Contacts that runs is configured.");
    await contacts.DisposeAsync();
    Require(!(await new ContactsClient(link).Search("Alice", default)).Configured, "Contacts that stopped is not configured again, nothing breaks.");
  }

  /// <summary>
  /// An app record that is not JSON, that names a pipe or socket only, or whose process is gone is no Contacts: nothing is
  /// suggested and nothing fails, also while a client opened before is kept. A record that is right again is used again.
  /// </summary>
  private static async Task AnUnreadableAppRecordIsNoContactsAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_a1", "Alice Example", Field("birthday", "bday", ["1980-03-12"]));
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);
    Require((await client.Search("Alice", default)).Configured, "Contacts runs.");

    contacts.WriteRecord(pid: 2_000_000_000);
    Require(!(await client.Search("Alice", default)).Configured, "A record whose process is gone is no Contacts, though a client is kept.");
    File.WriteAllText(contacts.RecordPath, "not json");
    Require(!(await client.Search("Alice", default)).Configured && !(await client.Cards("Alice Example", default)).Configured
            && !(await client.Birthdays(["Alice Example"], [], default)).Configured, "A record that is not JSON is no Contacts, for names, cards and birthdays.");
    contacts.WriteRecord(socketOnly: true);
    Require(!(await client.Search("Alice", default)).Configured, "A record with a pipe or socket only is no Contacts this engine reaches.");
    contacts.WriteRecord();
    Require((await client.Search("Alice", default)).Contacts.Length == 1 && (await client.Birthdays(["Alice Example"], [], default)).Contacts.Length == 1, "A record that is right again is used again at once.");
  }

  /// <summary>
  /// Contacts that started again with another token is found again from its app record, and the call is made once more; a
  /// call on the client that was let go ends as it would have. Contacts that refuses the token it gave too is not used.
  /// </summary>
  private static async Task ANewTokenIsReadAgainOnceAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_a1", "Alice Example");
    contacts.Add("person_b1", "Bob Example");
    using var link = new ContactsLink(contacts.Apps);
    var client = new ContactsClient(link);
    Require((await client.Search("Alice", default)).Configured, "Contacts runs.");

    var aliceReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var aliceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    contacts.HoldQuery = ("Alice", aliceReceived, aliceRelease);
    var slow = client.Search("Alice", default);
    await aliceReceived.Task.WaitAsync(TestWait.Limit);
    contacts.NewToken();
    var bob = await client.Search("Bob", default);
    Require(bob.Contacts.Single().Name == "Bob Example" && contacts.TokensSeen[^1] == contacts.Token && contacts.TokensSeen[^2] != contacts.Token,
        "A refused token is read again from the token file, and the call is made once more with it.");
    aliceRelease.TrySetResult();
    Require((await slow).Contacts.Single().Name == "Alice Example", "The call on the client that was let go is answered.");
    contacts.HoldQuery = null;

    contacts.RefuseEveryToken = true;
    var asked = contacts.TokensSeen.Count;
    Require(!(await client.Search("Bob", default)).Configured && contacts.TokensSeen.Count == asked + 2, "Contacts that refuses the token read again is asked once more, then not used.");
  }

  private static async Task SaysUnavailableForALateOrWrongAnswerAsync()
  {
    using var folder = new TempFolder();
    await using var contacts = new FakeContacts(folder.Path);
    contacts.Add("person_a1", "Alice Example");
    using var link = new ContactsLink(contacts.Apps);

    contacts.Delay = TimeSpan.FromSeconds(2);
    var late = new ContactsClient(link, TimeSpan.FromMilliseconds(200));
    var lateAnswer = false;
    try { await late.Search("Alice", default); } catch (OperationCanceledException) { lateAnswer = true; }
    Require(lateAnswer, "An answer that comes after the time is no answer: not configured would hide it, so the call fails.");
    var cards = false;
    try { await late.Cards("Alice Example", default); } catch (OperationCanceledException) { cards = true; }
    Require(cards, "Cards have their time too.");
    using var cancellation = new CancellationTokenSource(100);
    var cancelled = false;
    try { await new ContactsClient(link).Search("Alice", cancellation.Token); } catch (OperationCanceledException) { cancelled = true; }
    Require(cancelled, "A caller that leaves stops the wait.");

    contacts.Delay = TimeSpan.Zero;
    Require((await new ContactsClient(link, TimeSpan.FromMilliseconds(200)).Search("Alice", default)).Contacts.Length == 1, "The next call is answered at once: nothing was left waiting.");
    contacts.Broken = true;
    var wrong = false;
    try { await new ContactsClient(link).Search("Alice", default); } catch (InvalidDataException) { wrong = true; }
    Require(wrong, "A list that is not a list of persons with references is refused.");
    contacts.Broken = false;
    Require((await new ContactsClient(link).Search("Alice", default)).Configured, "Contacts is used again once it answers.");
  }

  /// <summary>A card's birthday becomes a life date; a card without a year (Apple's 1604) stays without one.</summary>
  private static void BirthdaysAreLifeDates()
  {
    Require(ContactBirthdays.Normalize("1980-03-12") == "1980-03-12" && ContactBirthdays.Normalize("19800312") == "1980-03-12", "A date with a year is kept.");
    Require(ContactBirthdays.Normalize("1980-03-12T00:00:00Z") == "1980-03-12", "The time of a date-time is left out.");
    Require(ContactBirthdays.Normalize("--0312") == "--03-12" && ContactBirthdays.Normalize("--03-12") == "--03-12", "A day without a year has two dashes.");
    Require(ContactBirthdays.Normalize("1604-02-29", "1604") == "--02-29" && ContactBirthdays.Normalize("1604-12-12") == "--12-12", "Apple's year 1604 is no birth year.");
    Require(ContactBirthdays.Normalize("2001-05-06", "2001") == "--05-06", "The year the card says it omitted is no birth year.");
    Require(ContactBirthdays.Normalize("1981-02-29") is null && ContactBirthdays.Normalize("0099-01-01") is null && ContactBirthdays.Normalize("soon") is null && ContactBirthdays.Normalize(null) is null, "Anything else is no birthday.");
  }

  /// <summary>Birthdays from contacts: matching by name, year-less days, birthdays already set and a no that is kept.</summary>
  private static void Suggestions()
  {
    ContactsClient.BirthdayContact Contact(string name, string birthday) => new(ContactRef.Person("c-" + name), name, birthday);
    ContactBirthdays.Person Person(string id, string name, string? born = null, params string[] other) => new(id, name, other, born, null);
    var people = new[]
    {
      Person("ann", "Ann Smith"),
      Person("jose", "José Álvarez"),
      Person("bo", "Bo Ek", "1990"),
      Person("set", "Cleo Set", "1970-01-02"),
      Person("year", "Dan Year", "1985"),
      Person("solo", "Eva"),
      Person("twin1", "Finn Twin"),
      Person("twin2", "Finn Twin"),
      Person("alias", "Granny", null, "Greta Holm"),
      Person("mixed", "Hans Mix"),
      Person("refused", "Ida No"),
      Person("leap", "Jo Leap", "1981"),
      Person("kari", "Kari Link") with { Links = [ContactRef.Person("c-kari-card")] },
      Person("lena", "Lena Lund"),
      Person("lenas", "L. Lund") with { Links = [ContactRef.Person("c-Lena Lund")] },
    };
    var contacts = new[]
    {
      Contact("Smith, Ann", "1980-03-12"),
      Contact("Jose Alvarez", "--07-04"),
      Contact("Bo Ek", "--05-06"),
      Contact("Cleo Set", "1971-09-09"),
      Contact("Dan Year", "1986-01-01"),
      Contact("Eva", "1999-01-01"),
      Contact("Finn Twin", "2000-01-01"),
      Contact("Greta Holm", "1950-12-24"),
      Contact("Greta Holm", "--12-24"),
      Contact("Hans Mix", "1960-01-01"),
      Contact("Hans Mix", "1961-01-01"),
      Contact("Ida No", "1975-05-05"),
      Contact("Jo Leap", "--02-29"),
      new(ContactRef.Person("c-kari-card"), "Karianne Other", "1970-07-07"),
      Contact("Lena Lund", "1965-06-06"),
    };
    var shared = new List<string>();
    var found = ContactBirthdays.Suggest(people, contacts, (personId, birthday) => personId == "refused" && birthday == "1975-05-05", shared)
        .ToDictionary(suggestion => suggestion.PersonId);
    Require(found["ann"] is { ContactName: "Smith, Ann", Birthday: "1980-03-12", Born: "1980-03-12" }, "Names match in any word order, without case or commas.");
    Require(found["jose"] is { Birthday: "--07-04", Born: null }, "Accents do not matter, and a day without a year asks the user for the year.");
    Require(found["bo"] is { Birthday: "--05-06", Born: "1990-05-06" }, "A day without a year joins the person's birth year.");
    Require(found["alias"] is { Born: "1950-12-24" }, "Other names match, and the same day without a year agrees with the dated one.");
    Require(!found.ContainsKey("set"), "A birthday the user already set is left alone.");
    Require(!found.ContainsKey("year"), "A contact with another year than the person's birth year is not offered.");
    Require(!found.ContainsKey("solo"), "A one-word name does not match.");
    Require(!found.ContainsKey("twin1") && !found.ContainsKey("twin2"), "A name two people share matches neither.");
    Require(!found.ContainsKey("mixed"), "Contacts that give two birthdays are not offered.");
    Require(!found.ContainsKey("refused"), "A birthday the user said no to is not offered again.");
    Require(!found.ContainsKey("leap"), "29 February is not offered in a year without one.");
    Require(found["kari"] is { ContactName: "Karianne Other", Born: "1970-07-07" }, "A person linked to a contact is offered that contact's birthday, whatever its name.");
    Require(found["lenas"] is { Born: "1965-06-06" } && !found.ContainsKey("lena"), "A contact linked to one person is not offered to another by its name.");
    Require(found.Count == 6, "Only the matching offers are made.");
    Require(shared.SequenceEqual(["Finn Twin"]), "The answer names the contact whose birthday two people with its name are not offered: " + string.Join(", ", shared));
    Require(ContactBirthdays.Suggest(people, contacts, (_, _) => false).Any(suggestion => suggestion.PersonId == "refused"), "Without the no, the offer is made.");
    Require(people.Where(ContactBirthdays.Lacks).Select(person => person.Id).SequenceEqual(people.Where(person => person.Id != "set").Select(person => person.Id)), "Only a person with a full birthday lacks no birthday; a birth year only still lacks one.");
  }

  /// <summary>What a contact card offers one person: only what they lack, and nothing the user said no to.</summary>
  private static void CardOffers()
  {
    ContactsClient.CardAddress Address(string kind, string street, string town = "Oslo") => new(kind, street, "0155", town, "", "");
    var card = new ContactsClient.Card(
        ContactRef.Person("c1"),
        "Smith, Ann",
        "--03-12",
        ["Annie", "Ann", "Granny"],
        [Address("home", "Storgata 5"), Address("other", "Hyttevegen 2", "Geilo"), Address("work", "Kontorgata 1"), Address("home", "", "Bergen"), Address("home", "Gamlevei 9")],
        [new("Acme", "Chef"), new("Old Firm", null)]);
    var ann = new ContactBirthdays.Person("ann", "Ann Smith", ["Granny"], "1980", null);
    var known = new ContactCards.Known(["Gamlevei 9, 0155 Oslo"], ["old firm"]);
    var offers = ContactCards.Offers(ann, card, known, (type, value) => type == "address" && value.StartsWith("Hyttevegen", StringComparison.Ordinal));
    Require(offers.Select(offer => $"{offer.Type}:{offer.Value}").SequenceEqual(new[] { "birthday:--03-12", "alias:Annie", "address:Storgata 5, 0155 Oslo", "workplace:Acme" }),
        "The card offers the birthday, a new nickname, a home address that is not known and a new workplace: " + string.Join(", ", offers.Select(offer => $"{offer.Type}:{offer.Value}")));
    Require(offers[0].Born == "1980-03-12", "A day without a year joins the person's birth year.");
    Require(offers[2] is { Kind: "home", Searches: ["Storgata 5 Oslo", "Storgata 5"] }, "An address offer has its place kind and the words to find it with, with the town and then without.");
    Require(offers[3] is { Text: "Acme · Chef", Title: "Chef" }, "A workplace offer says the title held there.");
    var set = ContactCards.Offers(ann with { Born = "1980-03-12" }, card, known, (_, _) => false);
    Require(set.All(offer => offer.Type != "birthday") && set.Any(offer => offer.Value.StartsWith("Hyttevegen", StringComparison.Ordinal) && offer.Kind == "other"), "A birthday already set is not offered; without the no, the other address is.");

    var others = new[] { new ContactsClient.Card(ContactRef.Person("c2"), "Ann Smith", null, [], [], []) };
    Require(ContactCards.CardOf(ann, new[] { card }, _ => true)?.ContactRef.Id == "c1", "A person's card is the one card whose name has their words.");
    Require(ContactCards.CardOf(ann, new[] { card, others[0] }, _ => true) is null, "Two cards with the person's name give no card.");
    Require(ContactCards.CardOf(ann, new[] { card }, _ => false) is null, "A name two people share gives no card.");
    Require(ContactCards.SharedName(ann, new[] { card }, _ => false) == "Smith, Ann" && ContactCards.SharedName(ann, new[] { card }, _ => true) is null,
        "The answer names the card that is not offered because two people have its name.");
    var linked = ann with { Links = [ContactRef.Person("c2")] };
    Require(ContactCards.CardOf(linked, new[] { card, others[0] }, _ => false)?.ContactRef.Id == "c2" && ContactCards.SharedName(linked, new[] { card }, _ => false) is null,
        "A linked person's card is the linked contact's, whatever the names, and a shared name does not keep it back.");
  }

  /// <summary>A field of a person as <c>contacts.people.get</c> gives it.</summary>
  private static JsonObject Field(string kind, string name, object[] values, JsonObject? parameters = null, string? label = null, bool excluded = false) => new()
  {
    ["kind"] = kind,
    ["name"] = name,
    ["label"] = label,
    ["values"] = new JsonArray(values.Select(value => value is JsonNode node ? node : JsonValue.Create(value.ToString())).ToArray()),
    ["params"] = parameters ?? new JsonObject(),
    ["excluded"] = excluded,
  };

  private sealed class TempFolder : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex-contacts-" + Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public void Dispose() => Directory.Delete(Path, recursive: true);
  }

  /// <summary>
  /// A person of the fake Contacts: an organisation has another kind, a person found by something other than the name
  /// (an e-mail address, another name) has <see cref="AlsoFound"/>, and one that is <see cref="Gone"/> is listed but not read.
  /// </summary>
  private sealed class FakePerson(string id, string name, params JsonObject[] fields)
  {
    public string Id { get; } = id;
    public string Name { get; } = name;
    public JsonObject[] Fields { get; } = fields;
    public string Kind { get; init; } = "person";
    public string? AlsoFound { get; init; }
    public bool Gone { get; init; }
  }

  /// <summary>
  /// Minnex Contacts as a local server: its app record in an apps folder, and <c>GET /api/v1/people?q=</c> and
  /// <c>GET /api/v1/people/&lt;id&gt;</c> answered the way Contacts answers them, from persons in memory (names found by
  /// the start of their words, accents and case left out).
  /// </summary>
  private sealed class FakeContacts : IAsyncDisposable
  {
    private readonly HttpListener listener = new();
    private readonly Task serving;
    private readonly int port;
    private readonly string tokenFile;
    private readonly List<FakePerson> people = [];
    private readonly List<string> queries = [];
    private readonly List<string> paths = [];
    private readonly List<string> tokens = [];
    private string token = "token-of-the-fake-contacts";

    public FakeContacts(string root)
    {
      Apps = Path.Combine(root, "apps");
      Directory.CreateDirectory(Apps);
      port = Port();
      listener.Prefixes.Add($"http://127.0.0.1:{port}/");
      listener.Start();
      tokenFile = Path.Combine(Apps, "contacts.token");
      File.WriteAllText(tokenFile, token);
      WriteRecord();
      serving = Task.Run(ServeAsync);
    }

    public string Apps { get; }

    /// <summary>The app record of Contacts.</summary>
    public string RecordPath => Path.Combine(Apps, "contacts.json");

    /// <summary>How long Contacts takes to answer.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>A search text Contacts answers slowly, and how slowly.</summary>
    public (string Text, TimeSpan Delay)? SlowQuery { get; set; }

    /// <summary>A search text Contacts holds until the test releases it, signalling receipt first.</summary>
    public (string Text, TaskCompletionSource Received, TaskCompletionSource Release)? HoldQuery { get; set; }

    /// <summary>A search text Contacts fails with an internal error.</summary>
    public string? FailingQuery { get; set; }

    /// <summary>Contacts answers a list that is not a list of persons.</summary>
    public bool Broken { get; set; }

    /// <summary>Contacts refuses every token, also the one of its token file.</summary>
    public bool RefuseEveryToken { get; set; }

    public IReadOnlyList<string> Queries => queries;

    public IReadOnlyList<string> Paths => paths;

    public IReadOnlyList<string> TokensSeen => tokens;

    public string Token => token;

    /// <summary>How many times the list (<c>list</c>) or one person (<c>get</c>) was asked for.</summary>
    public int Asked(string what)
    {
      lock (queries)
      {
        return paths.Count(path => what == "list" ? path == "/api/v1/people" : path.StartsWith("/api/v1/people/", StringComparison.Ordinal));
      }
    }

    public void Add(string id, string name, params JsonObject[] fields) => people.Add(new FakePerson(id, name, fields));

    public void Add(FakePerson person) => people.Add(person);

    /// <summary>Contacts takes another token, as after a restart on the same port: the old one is refused.</summary>
    public void NewToken()
    {
      token = "another-token-of-the-fake-contacts";
      File.WriteAllText(tokenFile, token);
    }

    /// <summary>Writes the app record: with this process, or <paramref name="pid"/>, at the URL and token file, or with a pipe or socket only.</summary>
    public void WriteRecord(int? pid = null, bool socketOnly = false)
    {
      var running = new JsonObject { ["pid"] = pid ?? Environment.ProcessId, ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) };
      if (socketOnly)
      {
        running["socket"] = OperatingSystem.IsWindows() ? @"\\.\pipe\minnex-contacts-test-" + port : Path.Combine(Apps, "contacts.sock");
      }
      else
      {
        running["url"] = $"http://127.0.0.1:{port}";
        running["tokenFile"] = tokenFile;
      }

      File.WriteAllText(RecordPath, new JsonObject
      {
        ["format"] = "minnex.app/1",
        ["app"] = "contacts",
        ["name"] = "Minnex Contacts",
        ["kind"] = "tool",
        ["version"] = "0.1.0",
        ["executable"] = "minnex-contacts",
        ["running"] = running,
      }.ToJsonString());
    }

    public async ValueTask DisposeAsync()
    {
      if (listener.IsListening)
      {
        listener.Stop();
        listener.Close();
      }

      await serving.ConfigureAwait(false);
    }

    private static int Port()
    {
      var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();
      return port;
    }

    private async Task ServeAsync()
    {
      while (listener.IsListening)
      {
        HttpListenerContext context;
        try
        {
          context = await listener.GetContextAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
          return;
        }

        _ = Task.Run(async () =>
        {
          try
          {
            await AnswerAsync(context).ConfigureAwait(false);
          }
          catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
          {
            // The caller left.
          }
          finally
          {
            context.Response.Close();
          }
        });
      }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
      var path = context.Request.Url!.AbsolutePath;
      if (path == "/health")
      {
        Write(context, 200, new JsonObject { ["status"] = "ok", ["app"] = "contacts", ["version"] = "0.1.0" });
        return;
      }

      // The token is checked as the call arrives, so a call accepted before a new token is answered after it.
      var authorization = context.Request.Headers["Authorization"] ?? string.Empty;
      var accepted = !RefuseEveryToken && authorization == $"Bearer {token}";
      var q = System.Web.HttpUtility.ParseQueryString(context.Request.Url.Query)["q"] ?? string.Empty;
      lock (queries)
      {
        tokens.Add(authorization.Replace("Bearer ", string.Empty, StringComparison.Ordinal));
        paths.Add(path);
        if (path == "/api/v1/people") queries.Add(context.Request.Url.Query.TrimStart('?'));
      }

      if (Delay > TimeSpan.Zero) await Task.Delay(Delay).ConfigureAwait(false);
      if (SlowQuery is { } slow && q.Contains(slow.Text, StringComparison.OrdinalIgnoreCase)) await Task.Delay(slow.Delay).ConfigureAwait(false);
      if (HoldQuery is { } hold && q.Contains(hold.Text, StringComparison.OrdinalIgnoreCase))
      {
        hold.Received.TrySetResult();
        await hold.Release.Task.ConfigureAwait(false);
      }
      if (!accepted)
      {
        Write(context, 401, Error("unauthorized", "No token."));
        return;
      }

      if (path == "/api/v1/people")
      {
        if (FailingQuery is { } failing && q.Contains(failing, StringComparison.OrdinalIgnoreCase))
        {
          Write(context, 500, Error("internal", "The search failed."));
          return;
        }

        var terms = Words(q);
        bool Found(string? text) => text is not null && terms.All(term => Words(text).Any(word => word.StartsWith(term, StringComparison.Ordinal)));
        var items = people
            .Where(person => Found(person.Name) || Found(person.AlsoFound))
            .Select(person => (JsonNode)Summary(person))
            .ToArray();
        Write(context, 200, Broken ? new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = "x" }), ["next"] = null } : new JsonObject { ["items"] = new JsonArray(items), ["next"] = null });
        return;
      }

      var id = path["/api/v1/people/".Length..];
      if (people.Find(person => person.Id == id && !person.Gone) is { } found)
      {
        var detail = Summary(found);
        detail["fields"] = new JsonArray(found.Fields.Select(field => (JsonNode)field.DeepClone()).ToArray());
        Write(context, 200, detail);
        return;
      }

      Write(context, 404, Error("not_found", $"There is no person {id}."));
    }

    private static string[] Words(string text) =>
        ContactBirthdays.Words(text).ToArray();

    private static JsonObject Summary(FakePerson person) => new()
    {
      ["ref"] = new JsonObject { ["app"] = "contacts", ["kind"] = "person", ["id"] = person.Id },
      ["id"] = person.Id,
      ["displayName"] = person.Name,
      ["aliases"] = new JsonArray(),
      ["kind"] = person.Kind,
      ["label"] = null,
      ["revision"] = 1,
      ["status"] = "active",
    };

    private static JsonObject Error(string code, string message) => new() { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static void Write(HttpListenerContext context, int status, JsonObject answer)
    {
      var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
      context.Response.StatusCode = status;
      context.Response.ContentType = "application/json";
      context.Response.OutputStream.Write(bytes);
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}

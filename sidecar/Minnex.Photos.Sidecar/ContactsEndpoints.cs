namespace Minnex.Photos.Sidecar;

internal static class ContactsEndpoints
{
  internal sealed record SearchRequest(string Query);

  public static void MapContactsEndpoints(this WebApplication app, string databasePath, ContactsLink? link)
  {
    var client = new ContactsClient(link);
    app.MapGet("/api/app/people/contacts/status", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var connected = link is not null && await link.IsRunningAsync(context.RequestAborted);
      return Results.Json(new { connected });
    });
    // Birthdays from contacts for people who have none, as offers the user accepts or says no to. A person linked to a
    // contact is looked up by the link, another by their names. pending says how many lookups are not done yet: asked
    // again, the answer has them. sharedNames are the contacts whose birthday is not offered because two people have
    // their name.
    app.MapGet("/api/app/people/contacts/birthdays", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      List<ContactBirthdays.Person> people;
      HashSet<(string PersonId, string OfferKey)> refusals;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        var registry = PeopleRegistry.Read(connection);
        people = Visible(PeopleInputs.ReadPersons(connection), registry);
        refusals = registry.OfferRejections;
      }

      var lacking = people.Where(ContactBirthdays.Lacks).ToList();
      ContactsClient.BirthdaysResult contacts;
      try
      {
        contacts = await client.Birthdays(
            lacking.Where(person => person.Links.Count == 0).SelectMany(person => person.OtherNames.Prepend(person.Name)),
            lacking.SelectMany(person => person.Links),
            context.RequestAborted);
      }
      catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
      {
        return Results.Json(new { error = new { code = "contacts_unavailable", message = "Contacts are unavailable." } }, statusCode: 503);
      }

      if (!contacts.Configured) return Results.Json(new { configured = false, suggestions = Array.Empty<object>() });
      var sharedNames = new List<string>();
      var suggestions = ContactBirthdays.Suggest(people, contacts.Contacts, (personId, birthday) => refusals.Contains((personId, ContactBirthdays.OfferKey(birthday))), sharedNames);
      return Results.Json(new { configured = true, suggestions, pending = contacts.Pending, sharedNames });
    });
    // What one person's contact card can add: a birthday, other names, addresses and workplaces they do not have yet. A
    // linked person's card is read by the link, and linked names the contacts they are linked to. sharedName is the
    // name of a card that is not offered because another person has that name too.
    app.MapGet("/api/app/people/{personId}/contact-card", async (HttpContext context, string personId) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      List<ContactBirthdays.Person> people;
      PeopleRegistry registry;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        registry = PeopleRegistry.Read(connection);
        people = Visible(PeopleInputs.ReadPersons(connection), registry);
      }

      if (people.Find(entry => entry.Id == personId) is not { } person)
        return Results.Json(new { error = new { code = "not_found", message = "There is no such person." } }, statusCode: 404);
      var owners = people
          .SelectMany(entry => entry.OtherNames.Prepend(entry.Name).Select(ContactBirthdays.Key).OfType<string>().Distinct().Select(key => (key, entry.Id)))
          .GroupBy(pair => pair.key, StringComparer.Ordinal)
          .ToDictionary(group => group.Key, group => group.Select(pair => pair.Id).Distinct().Count(), StringComparer.Ordinal);
      var cards = new List<ContactsClient.Card>();
      try
      {
        if (person.Links.Count > 0)
        {
          var found = await client.LinkedCards(person.Links, context.RequestAborted);
          if (!found.Configured) return Results.Json(new { configured = false, offers = Array.Empty<object>() });
          cards.AddRange(found.Cards);
        }
        else
        {
          foreach (var name in person.OtherNames.Prepend(person.Name).Where(name => ContactBirthdays.Key(name) is not null).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
          {
            var found = await client.Cards(name, context.RequestAborted);
            if (!found.Configured) return Results.Json(new { configured = false, offers = Array.Empty<object>() });
            cards.AddRange(found.Cards);
          }
        }
      }
      catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
      {
        return Results.Json(new { error = new { code = "contacts_unavailable", message = "Contacts are unavailable." } }, statusCode: 503);
      }

      bool Owned(string key) => owners.GetValueOrDefault(key) == 1;
      var linked = cards.Where(_ => person.Links.Count > 0).Select(found => new { contactRef = found.ContactRef, name = found.Name }).ToArray();
      var card = ContactCards.CardOf(person, cards, Owned);
      if (card is null) return Results.Json(new { configured = true, contactName = (string?)null, offers = Array.Empty<object>(), linked, sharedName = ContactCards.SharedName(person, cards, Owned) });
      var known = new ContactCards.Known(
          registry.Homes.Where(home => home.Stays.Any(stay => stay.PersonId == personId)).Select(home => home.Label ?? string.Empty).ToList(),
          registry.Workplaces.Where(work => work.Stints.Any(stint => stint.PersonId == personId)).Select(work => work.Name ?? string.Empty).ToList());
      var offers = ContactCards.Offers(person, card, known, (type, value) => registry.OfferRejections.Contains((personId, ContactCards.OfferKey(type, value))));
      return Results.Json(new { configured = true, contactName = card.Name, offers, linked, sharedName = (string?)null });
    });
    app.MapPost("/api/app/people/contacts/search", async (HttpContext context, SearchRequest request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var query = request.Query?.Trim();
      if (string.IsNullOrEmpty(query) || query.Length < 2 || query.Length > 200)
        return Results.BadRequest(new { error = new { code = "invalid_name", message = "Enter a name between 2 and 200 characters." } });
      try { return Results.Json(await client.Search(query, context.RequestAborted)); }
      catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
      {
        return Results.Json(new { error = new { code = "contacts_unavailable", message = "Contacts are unavailable. You can still enter a name." } }, statusCode: 503);
      }
    });
  }

  /// <summary>
  /// The active people with a name that are not hidden, with their other names and their links to persons of Contacts:
  /// hidden people are nowhere here.
  /// </summary>
  private static List<ContactBirthdays.Person> Visible(Dictionary<string, PersonRecord> persons, PeopleRegistry registry) =>
      persons.Values
          .Where(person => person.Active && !person.Hidden && !string.IsNullOrWhiteSpace(person.Name))
          .Select(person => new ContactBirthdays.Person(
              person.Id,
              person.Name!,
              registry.Aliases.GetValueOrDefault(person.Id) ?? [],
              person.Born,
              person.Died,
              (registry.Contacts.GetValueOrDefault(person.Id) ?? []).Where(contactRef => contactRef is { App: "contacts", Kind: "person" }).ToList()))
          .ToList();
}

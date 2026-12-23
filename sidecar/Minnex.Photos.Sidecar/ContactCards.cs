namespace Minnex.Photos.Sidecar;

/// <summary>
/// What one person's contact card can add to what minnex knows of them: a birthday, other names (the card's
/// nicknames), the places they live (the card's home and other addresses) and where they work (the card's
/// organisations). A person linked to a contact has that contact's card; another has a card when exactly one card's
/// name matches one of their names, as birthdays match (see <see cref="ContactBirthdays"/>). Each offer is something the person does not have yet and the user did not
/// say no to. Nothing is saved here: an offer is accepted through the person's own fields, homes or workplaces.
/// </summary>
internal static class ContactCards
{
  /// <summary>The kinds of offer from a contact card.</summary>
  public static readonly string[] OfferTypes = { "birthday", "alias", "address", "workplace" };

  /// <summary>The prefix of the offer key of a card offer the user said no to: "contact-birthday|--03-12".</summary>
  public const string OfferPrefix = "contact-";

  public static string OfferKey(string type, string value) => OfferPrefix + type + "|" + value;

  /// <summary>A place of the person's own, or a workplace they had: what the card is compared with.</summary>
  public sealed record Known(IReadOnlyList<string> HomeLabels, IReadOnlyList<string> Workplaces);

  /// <summary>
  /// One offer. <paramref name="Value"/> is what a no is kept for; <paramref name="Text"/> is what the user reads.
  /// A birthday has <paramref name="Born"/> (null while the year is needed); an address has the place kind and the
  /// words to search the address register with, best first (the register often knows a street without its town); a workplace has the title held there.
  /// </summary>
  public sealed record Offer(string Type, string Value, string Text, string? Born = null, string? Kind = null, IReadOnlyList<string>? Searches = null, string? Title = null);

  /// <summary>
  /// The person's card: the one card of the contact they are linked to, or without a link, the one card whose name has
  /// the same words as one of the person's names.
  /// </summary>
  /// <param name="ownedByPerson">whether a name key belongs to this person only, among everyone in the library</param>
  public static ContactsClient.Card? CardOf(ContactBirthdays.Person person, IEnumerable<ContactsClient.Card> cards, Func<string, bool> ownedByPerson)
  {
    var keys = person.OtherNames.Prepend(person.Name).Select(ContactBirthdays.Key).OfType<string>().Where(ownedByPerson).ToHashSet(StringComparer.Ordinal);
    var matched = cards
        .Where(card => person.Links.Count > 0 ? person.Links.Contains(card.ContactRef) : ContactBirthdays.Key(card.Name) is { } key && keys.Contains(key))
        .DistinctBy(card => card.ContactRef)
        .ToList();
    return matched.Count == 1 ? matched[0] : null;
  }

  /// <summary>
  /// The name of a card that is not the person's only because another person has that name too; null when there is none.
  /// A person linked to a contact has no such name.
  /// </summary>
  /// <param name="ownedByPerson">whether a name key belongs to this person only, among everyone in the library</param>
  public static string? SharedName(ContactBirthdays.Person person, IEnumerable<ContactsClient.Card> cards, Func<string, bool> ownedByPerson)
  {
    if (person.Links.Count > 0) return null;
    var keys = person.OtherNames.Prepend(person.Name).Select(ContactBirthdays.Key).OfType<string>().Where(key => !ownedByPerson(key)).ToHashSet(StringComparer.Ordinal);
    return cards.FirstOrDefault(card => ContactBirthdays.Key(card.Name) is { } key && keys.Contains(key))?.Name;
  }

  /// <summary>The offers of a card for a person, in the order the card gives them, those said no to left out.</summary>
  public static List<Offer> Offers(ContactBirthdays.Person person, ContactsClient.Card card, Known known, Func<string, string, bool> refused)
  {
    var offers = new List<Offer>();
    if (card.Birthday is { } birthday)
    {
      var contact = new ContactsClient.BirthdayContact(card.ContactRef, card.Name, birthday);
      foreach (var suggestion in ContactBirthdays.Suggest(new[] { person }, new[] { contact }, (_, value) => refused("birthday", value)))
      {
        offers.Add(new Offer("birthday", suggestion.Birthday, suggestion.Birthday, Born: suggestion.Born));
      }
    }

    var names = person.OtherNames.Prepend(person.Name).Select(Fold).ToHashSet(StringComparer.Ordinal);
    var nameWords = Fold(person.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    foreach (var nickname in card.Nicknames.Select(nickname => nickname.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
    {
      // A nickname that is the name, an other name, or one word of the name says nothing new.
      var folded = Fold(nickname);
      if (folded.Length == 0 || names.Contains(folded) || nameWords.Contains(folded) || refused("alias", nickname)) continue;
      offers.Add(new Offer("alias", nickname, nickname));
    }

    var homes = known.HomeLabels.Select(Fold).Where(label => label.Length > 0).ToList();
    foreach (var address in card.Addresses)
    {
      // A work address belongs to a workplace, and an address without a street cannot be found on the map.
      if (address.Kind == "work" || string.IsNullOrWhiteSpace(address.Street)) continue;
      var place = string.Join(' ', new[] { address.Postcode, address.Town }.Where(part => !string.IsNullOrWhiteSpace(part)));
      var text = string.Join(", ", new[] { address.Street, place, address.Country }.Where(part => !string.IsNullOrWhiteSpace(part)));
      var street = Fold(address.Street);
      if (homes.Any(label => label.Contains(street, StringComparison.Ordinal) || street.Contains(label, StringComparison.Ordinal)) || refused("address", text)) continue;
      if (offers.Any(offer => offer.Type == "address" && offer.Value == text)) continue;
      offers.Add(new Offer("address", text, text, Kind: address.Kind == "home" ? "home" : "other", Searches: new[] { string.Join(' ', new[] { address.Street, string.IsNullOrWhiteSpace(address.Town) ? address.Postcode : address.Town }.Where(part => !string.IsNullOrWhiteSpace(part))), address.Street.Trim() }.Distinct().ToArray()));
    }

    var workplaces = known.Workplaces.Select(Fold).ToHashSet(StringComparer.Ordinal);
    foreach (var org in card.Organizations)
    {
      var name = org.Name.Trim();
      if (workplaces.Contains(Fold(name)) || refused("workplace", name) || offers.Any(offer => offer.Type == "workplace" && offer.Value == name)) continue;
      offers.Add(new Offer("workplace", name, string.IsNullOrWhiteSpace(org.Title) ? name : $"{name} · {org.Title}", Title: org.Title));
    }

    return offers;
  }

  /// <summary>Text folded for comparing: case, accents and punctuation left out, words single-spaced.</summary>
  private static string Fold(string? text)
  {
    if (string.IsNullOrWhiteSpace(text)) return string.Empty;
    var folded = new System.Text.StringBuilder();
    foreach (var character in text.Normalize(System.Text.NormalizationForm.FormD))
    {
      if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
      folded.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
    }

    return string.Join(' ', folded.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
  }
}

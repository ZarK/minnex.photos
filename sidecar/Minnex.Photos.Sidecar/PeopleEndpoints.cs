using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The people routes (engine contract 3.3), mirrored as JSON-RPC methods of the same names:
/// <c>people.list</c>, <c>people.get</c>, <c>people.faces</c>, <c>people.suggestions</c>,
/// <c>people.unknownGroups</c>, <c>people.candidates</c>, <c>people.likeness</c>,
/// <c>faces.ofItem</c>, <c>people.familySuggestions</c>, <c>people.householdSuggestions</c>,
/// <c>people.familyTree</c>, <c>people.circles</c>, <c>places.peopleGo</c>, <c>people.cards</c>, and
/// face crops served from the stored tiers. A read the client gave up on stops where it is.
/// </summary>
public static class PeopleEndpoints
{
  public const int DefaultCropSize = 160;
  public const int MaxCropSize = 512;

  /// <summary>A crop shows the face and some of its surroundings: its side is this many times the face's larger side.</summary>
  public const double CropSideOverFace = 1.6;

  /// <summary>The box of an animal is the whole animal: its crop's side is this many times the box's larger side.</summary>
  public const double CropSideOverAnimal = 1.24;

  /// <summary>The most persons one <c>people.cards</c> request asks for.</summary>
  public const int MaxCards = 200;

  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  public static IEndpointRouteBuilder MapPeopleEndpoints(this IEndpointRouteBuilder app, string databasePath)
  {
    app.MapMethods("/api/app/people", ReadMethods, (HttpContext context, PeopleQueries queries) =>
    {
      var (offset, limit) = Page(context);
      var circle = context.Request.Query["circle"].ToString();
      if (Kind(context) is not { } kind)
      {
        return Invalid(context, "kind", "kind is person or animal.");
      }

      if (kind == "animal")
      {
        return Answer(context, () => Json(context, queries.ListPets(offset, limit, context.RequestAborted)));
      }

      return Answer(context, () => Json(context, queries.List(
          string.IsNullOrEmpty(circle) ? null : circle,
          SidecarApi.ParseBoolQuery(context, "favourites", false),
          SidecarApi.ParseBoolQuery(context, "noCircle", false),
          offset,
          limit,
          context.Request.Query["group"].ToString() is { Length: > 0 } group ? group : null,
          context.RequestAborted)));
    });

    // With keys=true, the groups of the list by id with the tag of each card (the first `limit` of those with
    // minDays to maxDays days; every one without a limit), and nothing but the counts when their tag is still ifTag.
    // kind=animal lists the groups of animals' faces (cats and dogs), kind=person (the default) the groups of people's.
    app.MapMethods("/api/app/people/unknown-groups", ReadMethods, (HttpContext context, PeopleQueries queries) =>
    {
      var minDays = Math.Max(1, SidecarApi.ParseIntQuery(context, "minDays", Minnex.Photos.Sidecar.People.UnknownGroupListing.RecurringMinimumDays));
      var faces = LeadFaces(SidecarApi.ParseIntQuery(context, "faces", PeopleQueries.LeadFacesPerGroup));
      if (Kind(context) is not { } kind)
      {
        return Invalid(context, "kind", "kind is person or animal.");
      }

      if (SidecarApi.ParseBoolQuery(context, "keys", false))
      {
        return Json(context, queries.UnknownGroupKeys(
            minDays,
            faces,
            context.Request.Query["ifTag"].ToString() is { Length: > 0 } tag ? tag : null,
            SidecarApi.ParseIntQuery(context, "maxDays", int.MaxValue),
            SidecarApi.ParseIntQuery(context, "limit", int.MaxValue),
            kind));
      }

      var (offset, limit) = Page(context);
      return Json(context, queries.UnknownGroups(minDays, offset, limit, faces, kind));
    });

    // The cards of some groups of the list, by id: those whose tag changed since the page read them.
    app.MapPost("/api/app/people/unknown-groups/cards", async (HttpContext context, PeopleQueries queries) =>
    {
      var body = await Body(context);
      if (body is null || Strings(body, "groupIds") is not { } groupIds || groupIds.Count > PeopleQueries.MaxPageSize)
      {
        return Invalid(context, "groupIds", $"groupIds is a list of up to {PeopleQueries.MaxPageSize} group ids.");
      }

      return Json(context, queries.UnknownGroupCards(groupIds, LeadFaces(body["faces"] is JsonValue faces && faces.TryGetValue<int>(out var asked) ? asked : PeopleQueries.LeadFacesPerGroup)));
    });

    app.MapMethods("/api/app/people/set-aside", ReadMethods, (HttpContext context, PeopleQueries queries) =>
    {
      var (offset, limit) = Page(context);
      var kind = context.Request.Query["kind"].ToString();
      return kind is "" or "you" or "lookAlikes"
          ? Json(context, queries.SetAside(kind == "" ? "you" : kind, offset, limit))
          : SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "kind must be you or lookAlikes.");
    });

    app.MapMethods("/api/app/people/unknown-groups/{groupId}", ReadMethods, (HttpContext context, PeopleQueries queries, string groupId) =>
    {
      var offset = Math.Max(0, SidecarApi.ParseIntQuery(context, "offset", 0));
      var limit = Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", PeopleQueries.GroupPageSize), 1, PeopleQueries.MaxPageSize);
      return Answer(context, () => queries.UnknownGroup(groupId, offset, limit, context.RequestAborted) is { } group
          ? Json(context, group)
          : NotFound(context, "unknown_group_not_found", $"No unknown group '{groupId}' exists now; groups are formed again as answers change."));
    });

    // More faces of an open "Who is this?" sheet: those it has not read yet, whatever was answered meanwhile.
    app.MapPost("/api/app/people/unknown-groups/{groupId}/faces", async (HttpContext context, PeopleQueries queries, string groupId) =>
    {
      var body = await Body(context);
      if (body is null || Strings(body, "seen") is not { } seen)
      {
        return Invalid(context, "seen", "seen is a list of the face ids the sheet has read.");
      }

      var limit = body["limit"] is JsonValue value && value.TryGetValue<int>(out var asked) ? Math.Clamp(asked, 1, PeopleQueries.MaxPageSize) : PeopleQueries.GroupPageSize;
      return queries.UnknownGroupFaces(groupId, seen, limit) is { } faces
          ? Json(context, faces)
          : NotFound(context, "unknown_group_not_found", $"No unknown group holds '{groupId}' now; groups are formed again as answers change.");
    });

    app.MapPost("/api/app/people/candidates", async (HttpContext context, PeopleQueries queries) =>
    {
      var body = await Body(context);
      if (body is null || Strings(body, "faceIds") is not { Count: > 0 } faceIds)
      {
        return Invalid(context, "faceIds", "faceIds is a list of one or more face ids.");
      }

      return Json(context, queries.Candidates(faceIds, Text(body, "aboutPersonId"), Strings(body, "excludedPersonIds"), body["photoFace"]?.GetValue<bool>() == true));
    });

    app.MapPost("/api/app/people/cards", async (HttpContext context, PeopleQueries queries) =>
    {
      var body = await Body(context);
      if (body is null || Strings(body, "personIds") is not { } personIds || personIds.Count > MaxCards)
      {
        return Invalid(context, "personIds", $"personIds is a list of up to {MaxCards} person ids.");
      }

      return Json(context, queries.Cards(personIds));
    });

    app.MapPost("/api/app/people/likeness", async (HttpContext context, PeopleQueries queries) =>
    {
      var body = await Body(context);
      if (body is null || Strings(body, "faceIds") is not { Count: > 0 } faceIds)
      {
        return Invalid(context, "faceIds", "faceIds is a list of the selected face ids.");
      }

      return Json(context, queries.Likeness(faceIds, Strings(body, "among") ?? Array.Empty<string>()));
    });

    app.MapMethods("/api/app/people/family-suggestions", ReadMethods, (HttpContext context, PeopleQueries queries) => Json(context, queries.FamilySuggestions()));
    app.MapMethods("/api/app/people/household-suggestions", ReadMethods, (HttpContext context, PeopleQueries queries) => Json(context, queries.HouseholdSuggestions()));
    app.MapMethods("/api/app/people/family-tree", ReadMethods, (HttpContext context, PeopleQueries queries) =>
    {
      var personId = context.Request.Query["personId"].ToString();
      return queries.FamilyTree(string.IsNullOrEmpty(personId) ? null : personId) is { } tree
          ? Json(context, tree)
          : NotFound(context, "no_family_tree", "A family tree needs the person who is you, or a person.");
    });
    app.MapMethods("/api/app/people/circles", ReadMethods, (HttpContext context, PeopleQueries queries) =>
    {
      var mode = context.Request.Query["mode"].ToString();
      if (mode is not ("" or "circles" or "years" or "around" or "untangle" or "seasons"))
      {
        return Invalid(context, "mode", "mode is circles, years, around, untangle or seasons.");
      }

      var (json, tag) = queries.Circles(mode.Length == 0 ? "circles" : mode, SidecarApi.ParseBoolQuery(context, "cameraOnly", false));
      return JsonText(context, json, tag);
    });
    app.MapMethods("/api/app/places/people-go", ReadMethods, (HttpContext context, PeopleQueries queries) =>
        Json(context, queries.PlacesPeopleGo(SidecarApi.ParseBoolQuery(context, "covered", false), Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", 50), 1, 1_000))));

    app.MapMethods("/api/app/people/status", ReadMethods, (HttpContext context, PeopleService people) => Json(context, new JsonObject
    {
      ["version"] = people.Version,
      ["loaded"] = people.Loaded,
      ["regroupPending"] = people.RegroupPending,
      ["loadTimeMs"] = Math.Round(people.LoadTime.TotalMilliseconds, 1),
      ["libraryLoadTimeMs"] = Math.Round(people.LibraryLoadTime.TotalMilliseconds, 1),
    }));

    app.MapMethods("/api/app/homes", ReadMethods, (HttpContext context, PeopleQueries queries) => Json(context, queries.Homes()));

    app.MapMethods("/api/app/workplaces", ReadMethods, (HttpContext context, PeopleQueries queries) => Json(context, queries.Workplaces()));

    app.MapMethods("/api/app/people/whereabouts", ReadMethods, (HttpContext context, PeopleQueries queries) => JsonText(context, queries.Whereabouts()));

    // parts=core leaves out what is worked out over the person's photos and faces: for pages that only name a person
    // or show their homes.
    // The person a reference of another app names: the one it was linked to, or the one that was merged into. A hidden
    // person is nobody here.
    IResult ByContact(HttpContext context, ContactRef contactRef)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var sql = new IntentSqlContext(connection);
      return IntentPeopleCommands.LinkedPerson(sql, contactRef) is { Hidden: false } person
          ? Results.Json(new { personId = person.Id, name = person.Name })
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "not_found", "No person in the library is linked to this reference.");
    }

    app.MapMethods("/api/app/people/by-contact", ReadMethods, (HttpContext context) =>
    {
      var query = context.Request.Query;
      return ContactRef.Of(query["app"].ToString(), query["kind"].ToString(), query["id"].ToString()) is { } contactRef
          ? ByContact(context, contactRef)
          : Invalid(context, "contactRef", "app, kind and id are required, each without ':'.");
    });

    // The same lookup by the stored key app:kind:id, as callers that keep the key ask it.
    app.MapMethods("/api/app/people/by-contact/{contactKey}", ReadMethods, (HttpContext context, string contactKey) =>
        ContactRef.FromKey(contactKey) is { } contactRef ? ByContact(context, contactRef) : Invalid(context, "contactKey", "contactKey is app:kind:id."));

    app.MapMethods("/api/app/people/{personId}", ReadMethods, (HttpContext context, PeopleQueries queries, string personId) =>
    {
      var parts = context.Request.Query["parts"].ToString();
      if (parts is not ("" or "all" or "core"))
      {
        return Invalid(context, "parts", "parts is all or core.");
      }

      return queries.Get(personId, core: parts == "core") is { } person ? Json(context, person) : NotFound(context, "person_not_found", $"No person '{personId}' exists.");
    });

    app.MapMethods("/api/app/people/{personId}/faces", ReadMethods, (HttpContext context, PeopleQueries queries, string personId) =>
    {
      var band = context.Request.Query["band"].ToString();
      if (band is not ("" or "look" or "maybe" or "auto" or "sure"))
      {
        return Invalid(context, "band", "band is look, maybe, auto or sure.");
      }

      // bands=look,maybe,auto,sure answers the first tiles of each band at once; first is one number for every band,
      // or one per band in the same order.
      var bands = context.Request.Query["bands"].ToString();
      if (bands.Length > 0)
      {
        var keys = bands.Split(',');
        var firsts = context.Request.Query["first"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
        var counts = new int[firsts.Length];
        var readable = firsts.Select((text, at) => int.TryParse(text, out counts[at]) && counts[at] >= 0).All(ok => ok);
        if (!readable || keys.Any(key => key is not ("look" or "maybe" or "auto" or "sure")) || keys.Distinct().Count() != keys.Length || (firsts.Length > 1 && firsts.Length != keys.Length))
        {
          return Invalid(context, "bands", "bands lists look, maybe, auto or sure once each, and first is one count or one per band.");
        }

        var asked = keys.Select((key, at) => (key, Math.Min(counts.Length == 0 ? PeopleQueries.DefaultPageSize : counts[Math.Min(at, counts.Length - 1)], PeopleQueries.MaxPageSize))).ToList();
        return queries.FacesByBand(personId, asked) is { } lists ? Json(context, lists) : NotFound(context, "person_not_found", $"No person '{personId}' exists.");
      }

      var (offset, limit) = Page(context);
      return queries.Faces(personId, band.Length == 0 ? null : band, offset, limit) is { } faces
          ? Json(context, faces)
          : NotFound(context, "person_not_found", $"No person '{personId}' exists.");
    });

    app.MapMethods("/api/app/people/{personId}/suggestions", ReadMethods, (HttpContext context, PeopleQueries queries, string personId) =>
    {
      var offset = Math.Max(0, SidecarApi.ParseIntQuery(context, "offset", 0));
      var limit = Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", PeopleQueries.MaxSuggestionTiles), 1, PeopleQueries.MaxSuggestionTiles);
      return Answer(context, () => queries.Suggestions(personId, offset, limit, context.RequestAborted) is { } suggestions
          ? Json(context, suggestions)
          : NotFound(context, "person_not_found", $"No person '{personId}' exists."));
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/faces", ReadMethods, (HttpContext context, PeopleQueries queries, string minnexItemId) =>
        queries.FacesOfItem(minnexItemId) is { } faces ? Json(context, faces) : NotFound(context, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found."));

    app.MapMethods("/api/app/faces/{faceId}/crop", ReadMethods, (HttpContext context, string faceId) => Crop(context, databasePath, faceId));

    app.MapMethods("/api/app/people/same-person", ReadMethods, (HttpContext context, PeopleService people, PeopleQueries queries) =>
    {
      var (offset, limit) = Page(context);
      return Json(context, PeopleSuggestionQueries.Of(databasePath, people, queries).SamePerson(
          offset,
          Math.Min(limit, 100),
          Math.Clamp(SidecarApi.ParseIntQuery(context, "faces", 4), 0, PeopleSuggestionQueries.MostFaces)));
    });

    app.MapMethods("/api/app/people/suggested", ReadMethods, (HttpContext context, PeopleService people, PeopleQueries queries) =>
    {
      var (offset, limit) = Page(context);
      var personIds = context.Request.Query["personIds"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
      return Json(context, PeopleSuggestionQueries.Of(databasePath, people, queries).Suggested(
          offset,
          limit,
          Math.Clamp(SidecarApi.ParseIntQuery(context, "faces", 4), 0, PeopleSuggestionQueries.MostFaces),
          personIds.Length > 0 ? personIds : null));
    });

    app.MapPost("/api/app/people/review-batch", async (HttpContext context, PeopleQueries queries) =>
    {
      var body = await Body(context);
      if (body is null)
      {
        return Invalid(context, "body", "Request body must be a JSON object.");
      }

      var maxFaces = PeopleQueries.DefaultReviewBatchFaces;
      if (body.TryGetPropertyValue("maxFaces", out var maxNode) && maxNode is not null)
      {
        if (maxNode is not JsonValue maxVal || !maxVal.TryGetValue<int>(out maxFaces))
        {
          return Invalid(context, "maxFaces", "maxFaces must be an integer.");
        }
      }

      string? personId = null;
      if (body.TryGetPropertyValue("personId", out var personNode) && personNode is not null)
      {
        if (personNode is not JsonValue personVal || !personVal.TryGetValue<string>(out var parsedId) || string.IsNullOrWhiteSpace(parsedId))
        {
          return Invalid(context, "personId", "personId must be a non-empty string.");
        }

        personId = parsedId;
      }

      string? groupId = null;
      if (body.TryGetPropertyValue("groupId", out var groupNode) && groupNode is not null)
      {
        if (groupNode is not JsonValue groupVal || !groupVal.TryGetValue<string>(out var parsedGroupId) || string.IsNullOrWhiteSpace(parsedGroupId))
        {
          return Invalid(context, "groupId", "groupId must be a non-empty string.");
        }

        groupId = parsedGroupId;
      }

      if (personId is not null && groupId is not null)
      {
        return Invalid(context, "groupId", "Specify either personId or groupId, not both.");
      }

      IReadOnlyList<string>? skippedKeys = null;
      if (body.TryGetPropertyValue("skippedKeys", out var skippedNode) && skippedNode is not null)
      {
        if (Strings(body, "skippedKeys") is not { } parsedSkipped || parsedSkipped.Count > PeopleQueries.MaxSkippedBatchKeys)
        {
          return Invalid(context, "skippedKeys", $"skippedKeys must be a list of up to {PeopleQueries.MaxSkippedBatchKeys} strings.");
        }

        skippedKeys = parsedSkipped;
      }

      return Answer(context, () => queries.NextReviewBatch(maxFaces, personId, skippedKeys, context.RequestAborted, groupId) is { } batch
          ? Json(context, batch)
          : groupId is not null
              ? NotFound(context, "group_not_found", $"No unknown group '{groupId}' exists.")
              : NotFound(context, "person_not_found", $"No person '{personId}' exists."));
    });
    return app;
  }

  /// <summary>
  /// A face crop: a square around the face, <see cref="CropSideOverFace"/> times its larger side,
  /// kept on the picture, from the large tier its detection read (or the tier the minnex item shows
  /// for a drawn face), turned as the user turned the photo, as JPEG. A face in a minnex item a hidden
  /// person or pet veils is served only for that person's own surfaces (<c>personId</c>); a face in a photo
  /// that is out of sight (sensitive, or without an assessment and kept out as a flagged photo is) or no longer in the library never is.
  /// </summary>
  private static IResult Crop(HttpContext context, string databasePath, string faceId)
  {
    var size = Math.Clamp(SidecarApi.ParseIntQuery(context, "size", DefaultCropSize), 16, MaxCropSize);
    var forPerson = context.Request.Query["personId"].ToString();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var source = ReadCropSource(connection, faceId, forPerson);
    switch (source.Refusal)
    {
      case "face_not_found":
        return NotFound(context, "face_not_found", $"No face '{faceId}' exists.");
      case "face_veiled":
        return NotFound(context, "face_veiled", "The face is in a photo a hidden person veils.");
      case "face_out_of_sight":
        return NotFound(context, "face_out_of_sight", "The face is in a photo that is out of sight.");
    }

    var (box, minnexItemId, tier, version, sideOver) = (source.Box, source.MinnexItemId!, source.Tier, source.Version!, source.SideOver);
    if (tier is null || !File.Exists(tier))
    {
      return NotFound(context, "face_picture_missing", "The picture of the face's minnex item is not stored yet.");
    }

    var turns = PeopleQueries.QuarterTurns(connection, minnexItemId);
    var tag = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{faceId}|{version}|{size}|{turns}|{tier}|{sideOver}")))[..32];
    if (context.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal))
    {
      return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    var bytes = CropPicture(tier, box, size, turns, sideOver);
    context.Response.Headers.CacheControl = "private, no-cache";
    context.Response.Headers.ETag = $"\"{tag}\"";
    return Results.Bytes(bytes, "image/jpeg");
  }

  /// <summary>
  /// What a crop is cut from, or why none is served (<see cref="CropSource.Refusal"/>: <c>face_not_found</c>,
  /// <c>face_veiled</c>, <c>face_out_of_sight</c>): the face's box, its minnex item, the tier, a version for the tag and
  /// the side over the box, <see cref="CropSideOverAnimal"/> for an animal face and <see cref="CropSideOverFace"/> for a
  /// person's. The hiding checks are the same for both kinds.
  /// </summary>
  internal static CropSource ReadCropSource(Microsoft.Data.Sqlite.SqliteConnection connection, string faceId, string forPerson)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT f.box_x, f.box_y, f.box_w, f.box_h, f.updated_at, m.id,
               COALESCE(t.file_path, shown.file_path, t_med.file_path, shown_med.file_path), f.kind,
               {ShownItems.ShowsHiddenPerson("m.id", "$person")},
               m.state <> 'active'
               OR EXISTS (SELECT 1 FROM item_sensitivity AS s WHERE s.minnex_item_id = m.id AND s.assessed = 1 AND s.out_of_sight = 1)
               OR {ShownItems.UncheckedKeptOut("m.id")}
               OR EXISTS (SELECT 1 FROM left_out_photos AS out WHERE out.minnex_item_id = m.id)
               OR {ShownItems.AppleHidden("m.id")}
        FROM faces AS f
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = f.minnex_item_id), f.minnex_item_id)
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = f.revision_id AND t.size_tier = 'large'
        LEFT JOIN thumbnail_artifacts AS shown ON shown.revision_id = m.shown_revision_id AND shown.size_tier = 'large'
        LEFT JOIN thumbnail_artifacts AS t_med ON t_med.revision_id = f.revision_id AND t_med.size_tier = 'medium'
        LEFT JOIN thumbnail_artifacts AS shown_med ON shown_med.revision_id = m.shown_revision_id AND shown_med.size_tier = 'medium'
        WHERE f.id = $id;
        """;
    command.Parameters.AddWithValue("$id", faceId);
    command.Parameters.AddWithValue("$person", forPerson);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return new CropSource("face_not_found", default, null, null, null, CropSideOverFace);
    }

    var sideOver = reader.GetString(7) == FaceSchema.KindAnimal ? CropSideOverAnimal : CropSideOverFace;
    var refusal = reader.GetInt64(8) == 1 ? "face_veiled" : reader.GetInt64(9) == 1 ? "face_out_of_sight" : null;
    return new CropSource(
        refusal,
        new FaceBox(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3)),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(6)),
        reader.GetString(4),
        sideOver);
  }

  /// <summary>
  /// A face crop as JPEG: <paramref name="size"/> pixels a side, cut from a tier and turned as the user turned the photo.
  /// Its side is <paramref name="sideOver"/> times the box's larger side: <see cref="CropSideOverFace"/> for a person's
  /// face, <see cref="CropSideOverAnimal"/> for an animal's.
  /// </summary>
  internal static byte[] CropPicture(string tier, FaceBox box, int size, int turns, double sideOver = CropSideOverFace)
  {
    using var picture = OpenForCrop(tier, box, size, sideOver);
    var side = Math.Min(Math.Max(1, (int)Math.Round(Math.Max(box.Width * picture.Width, box.Height * picture.Height) * sideOver)), Math.Min(picture.Width, picture.Height));
    var left = Math.Clamp((int)Math.Round((box.CenterX * picture.Width) - (side / 2.0)), 0, picture.Width - side);
    var top = Math.Clamp((int)Math.Round((box.CenterY * picture.Height) - (side / 2.0)), 0, picture.Height - side);
    using var cropped = picture.Crop(left, top, side, side);
    using var resized = cropped.Resize(size / (double)side, kernel: Enums.Kernel.Lanczos3);
    using var turned = turns switch { 1 => resized.Rot90(), 2 => resized.Rot180(), 3 => resized.Rot270(), _ => resized.Copy() };
    return turned.JpegsaveBuffer(q: 85, keep: Enums.ForeignKeep.None);
  }

  /// <summary>
  /// The picture a crop is cut from: a JPEG tier is decoded at a half, a quarter or an eighth of its size when the
  /// crop still has at least <paramref name="size"/> pixels a side there.
  /// </summary>
  internal static Image OpenForCrop(string tier, FaceBox box, int size, double sideOver = CropSideOverFace)
  {
    var picture = Image.NewFromFile(tier);
    var side = Math.Max(box.Width * picture.Width, box.Height * picture.Height) * sideOver;
    var shrink = 1;
    while (shrink < 8 && side / (shrink * 2) >= size)
    {
      shrink *= 2;
    }

    if (shrink == 1 || !(picture.Contains("vips-loader") && picture.Get("vips-loader") as string == "jpegload"))
    {
      return picture;
    }

    picture.Dispose();
    return Image.NewFromFile(tier, kwargs: new VOption { { "shrink", shrink } });
  }

  /// <summary>The kind a route is asked for: <c>person</c> (the default) or <c>animal</c>; null for any other value.</summary>
  private static string? Kind(HttpContext context) => context.Request.Query["kind"].ToString() switch
  {
    "" or "person" => "person",
    "animal" => "animal",
    _ => null,
  };

  /// <summary>What a crop is cut from, or why none is served.</summary>
  internal sealed record CropSource(string? Refusal, FaceBox Box, string? MinnexItemId, string? Tier, string? Version, double SideOver);

  private static (int Offset, int Limit) Page(HttpContext context) => (
      Math.Max(0, SidecarApi.ParseIntQuery(context, "offset", 0)),
      Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", PeopleQueries.DefaultPageSize), 1, PeopleQueries.MaxPageSize));

  /// <summary>How many lead faces a group's card shows.</summary>
  private static int LeadFaces(int asked) => Math.Clamp(asked, 0, 64);

  private static IResult Json(HttpContext context, JsonObject body)
  {
    body["traceId"] = SidecarApi.ReadTraceId(context);
    body["spanId"] = SidecarApi.ReadSpanId(context);
    return Results.Text(body.ToJsonString(), "application/json");
  }

  /// <summary>
  /// An answer kept as JSON text, with the trace added. With a tag, a client that holds the same answer is told so
  /// (304) instead of being sent it again.
  /// </summary>
  private static IResult JsonText(HttpContext context, string json, string? tag = null)
  {
    if (tag is not null)
    {
      context.Response.Headers.CacheControl = "private, no-cache";
      context.Response.Headers.ETag = $"\"{tag}\"";
      if (context.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal))
      {
        return Results.StatusCode(StatusCodes.Status304NotModified);
      }
    }

    var trace = new JsonObject { ["traceId"] = SidecarApi.ReadTraceId(context), ["spanId"] = SidecarApi.ReadSpanId(context) }.ToJsonString();
    return Results.Text(string.Concat(json.AsSpan(0, json.Length - 1), ",", trace.AsSpan(1)), "application/json");
  }

  /// <summary>Runs a read; one the client gave up on while it ran answers 499 and stops where it is.</summary>
  private static IResult Answer(HttpContext context, Func<IResult> read)
  {
    try
    {
      return read();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
      return SidecarApi.ErrorResult(context, 499, "request_aborted", "The request was given up before it was answered.");
    }
  }

  private static IResult NotFound(HttpContext context, string code, string message) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, code, message);

  private static IResult Invalid(HttpContext context, string field, string message) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", message, new { field });

  private static async Task<JsonObject?> Body(HttpContext context)
  {
    try
    {
      return await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted) as JsonObject;
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static string? Text(JsonObject body, string name) =>
      body[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

  private static IReadOnlyList<string>? Strings(JsonObject body, string name)
  {
    if (body[name] is not JsonArray array)
    {
      return null;
    }

    var values = new List<string>(array.Count);
    foreach (var entry in array)
    {
      if (entry is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0)
      {
        values.Add(text);
      }
      else
      {
        return null;
      }
    }

    return values;
  }
}

/// <summary>The faces part of <c>minnexItems.get</c>: the faces of the minnex item as <c>faces.ofItem</c> gives them.</summary>
internal sealed class FacesDetailPart : IMinnexItemDetailPart
{
  private readonly PeopleQueries queries;

  public FacesDetailPart(PeopleQueries queries)
  {
    this.queries = queries;
  }

  public string Include => "faces";

  public void Write(Utf8JsonWriter writer, Microsoft.Data.Sqlite.SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    var faces = queries.FacesOfItem(minnexItemId) ?? new JsonObject { ["minnexItemId"] = minnexItemId, ["detection"] = new JsonObject { ["state"] = "no_input" } };
    faces.WriteTo(writer);
  }
}

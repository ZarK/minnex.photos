using Minnex.Photos.Sidecar;

/// <summary>Homes with members, workplaces with sites and stints, places people go and dismissed recurring places.</summary>
internal static class IntentPlaceTests
{
  public static void Run()
  {
    HomesTakeTheRadiusOfTheirKindAndValidate();
    MultipleDisjointStaysDuplicateReuseAndIndependentEditsWithUndo();
    BornAndDiedBoundsApplyToHomesAndWorkplaces();
    LosslessMigrationUpgradesLegacyHomesAndIsIdempotent();
    ANewHomeInBetweenMakesRoom();
    SharedHomeStaysAndSuggestionsRejected();
    WorkplacesAddOfficesAndWidenOverlappingStints();
    PlacesPeopleGoKeepSmallRadiiAndAreasTheirOwn();
    DismissalsKeepTheirCentreAndRadius();
    Console.WriteLine("Intent place tests passed.");
  }

  private static void HomesTakeTheRadiusOfTheirKindAndValidate()
  {
    using var library = new IntentTestLibrary();
    var owner = Person(library, "Anna");
    var cabin = library.Run("homes.add", new { kind = "cabin", label = "The cabin", location = new { lat = 61.2, lon = 9.1 }, from = "2001-06" }, new[] { owner }, surface: "what_is_this_place");
    var homeId = cabin.Created["homeId"]!.GetValue<string>();
    var stayId = cabin.Created["stayId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT kind || '|' || label || '|' || latitude || '|' || longitude || '|' || radius_m || '|' || state FROM homes;") == "cabin|The cabin|61.2|9.1|150.0|active", "A home record keeps its physical fields; a cabin's radius is 150 m.");
    Require(library.Scalar<string>("SELECT home_id || '|' || person_id || '|' || from_month || '|' || coalesce(to_month, 'open') || '|' || state FROM home_stays WHERE id = $id;", ("$id", stayId)) == $"{homeId}|{owner}|2001-06|open|active", "A home stay keeps the resident's period.");
    Require(cabin.AffectedPersonIds.SequenceEqual(new[] { owner }), "Home changes are about their resident.");
    library.Fails("homes.add", new { kind = "castle" }, new[] { owner }, "payload.kind");
    library.Fails("homes.add", new { kind = "home", radius = 10 }, new[] { owner }, "payload.radius");
    library.Fails("homes.add", new { kind = "home", from = "2001-6" }, new[] { owner }, "payload.from");
    library.Fails("homes.add", new { kind = "home", from = "2005-01", to = "2004-12" }, new[] { owner }, "payload.to");
    library.Fails("homes.add", new { kind = "home", from = "2005", to = "2004" }, new[] { owner }, "payload.to");
    library.Fails("homes.add", new { kind = "home" }, null, "targets");
    var years = library.Run("homes.add", new { kind = "other", label = "The boat", location = new { lat = 60.1, lon = 10.2 }, from = "2014", to = "2015" }, new[] { owner });
    Require(
        library.Scalar<string>("SELECT from_month || '|' || to_month FROM home_stays WHERE id = $id;", ("$id", years.Created["stayId"]!.GetValue<string>())) == "2014-01|2015-12",
        "A period given in years keeps the months they stand for, January to December.");
    library.Run("homes.update", new { label = "Our cabin", stays = new[] { new { stayId, to = "2010-08" } } }, new[] { homeId });
    Require(library.Scalar<string>("SELECT h.label || '|' || s.to_month FROM homes AS h JOIN home_stays AS s ON s.home_id = h.id WHERE h.id = $id;", ("$id", homeId)) == "Our cabin|2010-08", "An update changes the fields it names.");
    var removed = library.Run("homes.remove", targets: new[] { homeId });
    Require(library.Scalar<string>("SELECT state FROM homes WHERE id = $id;", ("$id", homeId)) == "removed"
        && library.Scalar<string>("SELECT state FROM home_stays WHERE id = $id;", ("$id", stayId)) == "removed", "Removing a home marks the place and its stays removed.");
    library.Fails("homes.update", new { label = "x" }, new[] { homeId }, "targets[0]");
    library.Run("undo", new { changeSetId = removed.ChangeSetId });
    Require(library.Scalar<string>("SELECT state FROM homes WHERE id = $id;", ("$id", homeId)) == "active"
        && library.Scalar<string>("SELECT state FROM home_stays WHERE id = $id;", ("$id", stayId)) == "active", "Undoing homes.remove restores both the place and its stays.");
  }

  private static void MultipleDisjointStaysDuplicateReuseAndIndependentEditsWithUndo()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna Berg", born: "1948-04-10");
    var olav = Person(library, "Olav Lund", born: "1946-02-05");
    var kari = Person(library, "Kari Solberg", born: "1978-05-10");

    // Create home with Anna's childhood stay, then reuse homeId to add her adult return stay and Olav's stay.
    var first = library.Run("homes.add", new { kind = "home", label = "Fjellveien 12", location = new { lat = 59.91, lon = 10.75 }, from = "1948-04", to = "1970-06" }, new[] { anna });
    var homeId = first.Created["homeId"]!.GetValue<string>();
    var annaStay1 = first.Created["stayId"]!.GetValue<string>();

    var returned = library.Run("homes.add", new { homeId, from = "1981-04", to = "2016-04", stays = new[] { new { personId = olav, from = "1981-04", to = "2020-08" } } }, new[] { anna });
    var annaStay2 = returned.Created["stayId"]!.GetValue<string>();
    Require(returned.Created["homeId"]!.GetValue<string>() == homeId, "Reusing homeId attaches stays to the existing place without duplicating it.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM homes WHERE state = 'active';") == 1, "Only one physical home row exists.");
    Require(library.Rows("SELECT person_id || '|' || from_month || '|' || to_month FROM home_stays WHERE home_id = $id AND state = 'active' ORDER BY from_month, person_id;", ("$id", homeId))
        .SequenceEqual(new[] { $"{anna}|1948-04|1970-06", $"{anna}|1981-04|2016-04", $"{olav}|1981-04|2020-08" }),
        "One person can hold multiple disjoint stays at the same physical address alongside other residents.");

    // Shared home rejects ambiguous top-level from/to.
    library.Fails("homes.update", new { to = "2015-01" }, new[] { homeId }, "payload.stays");

    // Edit Anna's second stay and add Kari without touching Olav's stay.
    var edited = library.Run("homes.update", new
    {
      stays = new[] { new { stayId = annaStay2, to = "2011-08" } },
      addStays = new[] { new { personId = kari, from = "2002-01", to = "2011-08" } },
    }, new[] { homeId });
    var kariStay = edited.Created["stayId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", annaStay2)) == "2011-08", "Editing one stay updates only that stay.");
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE person_id = $p AND state = 'active';", ("$p", olav)) == "2020-08", "Editing one resident leaves co-residents untouched.");

    // Remove Kari's stay only; home and other residents remain active.
    var removedKari = library.Run("homes.update", new { removeStays = new[] { kariStay } }, new[] { homeId });
    Require(library.Scalar<string>("SELECT state FROM home_stays WHERE id = $id;", ("$id", kariStay)) == "removed"
        && library.Scalar<string>("SELECT state FROM homes WHERE id = $id;", ("$id", homeId)) == "active",
        "Removing one resident's stay leaves the shared home and other residents active.");

    // Undo restores Kari's stay, then Undo restores Anna's previous dates and removes Kari's add, then Undo removes the reuse stays.
    library.Run("undo", new { changeSetId = removedKari.ChangeSetId });
    Require(library.Scalar<string>("SELECT state FROM home_stays WHERE id = $id;", ("$id", kariStay)) == "active", "Undo restores a removed stay.");
    library.Run("undo", new { changeSetId = edited.ChangeSetId });
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", annaStay2)) == "2016-04"
        && library.Scalar<long>("SELECT COUNT(*) FROM home_stays WHERE id = $id AND state = 'active';", ("$id", kariStay)) == 0,
        "Undo reverts stay date edits and added stays.");

    // Removing the last active stay on a home marks the home removed, and Undo restores both.
    var solo = library.Run("homes.add", new { kind = "cabin", label = "Solo", from = "2010-01", to = "2015-12" }, new[] { kari });
    var soloHome = solo.Created["homeId"]!.GetValue<string>();
    var soloStay = solo.Created["stayId"]!.GetValue<string>();
    var droppedLast = library.Run("homes.update", new { removeStays = new[] { soloStay } }, new[] { soloHome });
    Require(library.Scalar<string>("SELECT state FROM homes WHERE id = $id;", ("$id", soloHome)) == "removed", "Removing the last active stay removes the home.");
    library.Run("undo", new { changeSetId = droppedLast.ChangeSetId });
    Require(library.Scalar<string>("SELECT state FROM homes WHERE id = $id;", ("$id", soloHome)) == "active"
        && library.Scalar<string>("SELECT state FROM home_stays WHERE id = $id;", ("$id", soloStay)) == "active",
        "Undoing removal of the last stay restores both the home and the stay.");

    // Overlapping stays for the same person at the same home are rejected on both add and update.
    library.Fails("homes.add", new { homeId, stays = new[] { new { personId = anna, from = "1968-01", to = "1975-01" } } }, Array.Empty<string>(), "payload.stays");
    library.Fails("homes.update", new { stays = new[] { new { stayId = annaStay1, to = "1985-01" } } }, new[] { homeId }, "payload.stays");

    // Verify annaStay1 was never modified.
    Require(library.Scalar<string>("SELECT from_month || '|' || to_month FROM home_stays WHERE id = $id;", ("$id", annaStay1)) == "1948-04|1970-06", "Earlier stay remains untouched.");
  }

  private static void BornAndDiedBoundsApplyToHomesAndWorkplaces()
  {
    using var library = new IntentTestLibrary();
    var deceased = Person(library, "Henrik Berg", born: "1918-04-11");
    library.Run("people.update", new { died = "1999-04-30" }, new[] { deceased }, surface: "person_page");

    // Negative cases: before birth, open-ended for deceased, after death, on both homes and workplaces.
    library.Fails("homes.add", new { kind = "home", from = "1915-01", to = "1950-12" }, new[] { deceased }, "payload.from");
    library.Fails("homes.add", new { kind = "home", from = "1940-01" }, new[] { deceased }, "payload.to");
    library.Fails("homes.add", new { kind = "home", from = "1940-01", to = "2001-01" }, new[] { deceased }, "payload.to");
    library.Fails("homes.add", new { kind = "home", from = "2000-01", to = "2002-01" }, new[] { deceased }, "payload.from");
    library.Fails("workplaces.add", new { name = "Harbour Works", people = new[] { new { personId = deceased, from = "1915-01", to = "1960-01" } } }, null, "payload.people[0].from");
    library.Fails("workplaces.add", new { name = "Harbour Works", people = new[] { new { personId = deceased, from = "1940-01" } } }, null, "payload.people[0].to");
    library.Fails("workplaces.add", new { name = "Harbour Works", people = new[] { new { personId = deceased, from = "1940-01", to = "2000-01" } } }, null, "payload.people[0].to");

    // Positive cases within [born, died] succeed, including year-only matching birth year.
    var validHome = library.Run("homes.add", new { kind = "home", label = "Parkveien 4", from = "1918", to = "1999-04" }, new[] { deceased });
    var homeId = validHome.Created["homeId"]!.GetValue<string>();
    var stayId = validHome.Created["stayId"]!.GetValue<string>();
    library.Fails("homes.update", new { stays = new[] { new { stayId, to = (string?)null } } }, new[] { homeId }, "payload.stays[0].to");
    library.Fails("homes.update", new { stays = new[] { new { stayId, to = "1999-05" } } }, new[] { homeId }, "payload.stays[0].to");

    var validWork = library.Run("workplaces.add", new { name = "Harbour Works", people = new[] { new { personId = deceased, from = "1940-01", to = "1985-12" } } });
    var workId = validWork.Created["workplaceId"]!.GetValue<string>();
    var stintId = library.Scalar<string>("SELECT id FROM workplace_stints WHERE workplace_id = $id;", ("$id", workId));
    library.Fails("workplaces.update", new { stints = new[] { new { stintId, to = (string?)null } } }, new[] { workId }, "payload.stints[0].to");
    library.Fails("workplaces.update", new { stints = new[] { new { stintId, to = "1999-05" } } }, new[] { workId }, "payload.stints[0].to");

    // Setting died AFTER an open-ended stay and workplace stint already exist is allowed, and shortening them to died succeeds + supports Undo.
    var laterDeceased = Person(library, "Astrid Lund", born: "1930-05-01");
    var openHome = library.Run("homes.add", new { kind = "home", label = "Granveien 8", from = "1960-01" }, new[] { laterDeceased });
    var openHomeId = openHome.Created["homeId"]!.GetValue<string>();
    var openStayId = openHome.Created["stayId"]!.GetValue<string>();
    var openWork = library.Run("workplaces.add", new { name = "Nordic Press", people = new[] { new { personId = laterDeceased, from = "1965-01" } } });
    var openWorkId = openWork.Created["workplaceId"]!.GetValue<string>();
    var openStintId = library.Scalar<string>("SELECT id FROM workplace_stints WHERE workplace_id = $id;", ("$id", openWorkId));
    library.Run("people.update", new { died = "2008-10-12" }, new[] { laterDeceased }, surface: "person_page");
    var shortenedHome = library.Run("homes.update", new { stays = new[] { new { stayId = openStayId, to = "2008-10" } } }, new[] { openHomeId });
    var shortenedWork = library.Run("workplaces.update", new { stints = new[] { new { stintId = openStintId, to = "2008-10" } } }, new[] { openWorkId });
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", openStayId)) == "2008-10"
        && library.Scalar<string>("SELECT to_month FROM workplace_stints WHERE id = $id;", ("$id", openStintId)) == "2008-10",
        "Shortening overflowing stays and stints to the death month succeeds.");
    library.Run("undo", new { changeSetId = shortenedHome.ChangeSetId });
    library.Run("undo", new { changeSetId = shortenedWork.ChangeSetId });
    Require(library.Scalar<string?>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", openStayId)) is null
        && library.Scalar<string?>("SELECT to_month FROM workplace_stints WHERE id = $id;", ("$id", openStintId)) is null,
        "Undo restores the prior dates after shortening to death.");
  }

  private static void LosslessMigrationUpgradesLegacyHomesAndIsIdempotent()
  {
    var tempRoot = Directory.CreateTempSubdirectory("minnex-home-mig-").FullName;
    try
    {
      var dbPath = Path.Combine(tempRoot, "legacy.sqlite");
      using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
      {
        connection.Open();
        using var command = connection.CreateCommand();
        // Seed a legacy pre-decoupling database with person_homes + person_home_members.
        command.CommandText = """
            CREATE TABLE person_homes (
              id TEXT PRIMARY KEY,
              person_id TEXT,
              kind TEXT,
              label TEXT,
              latitude REAL,
              longitude REAL,
              radius_m REAL,
              from_month TEXT,
              to_month TEXT,
              state TEXT,
              created_at TEXT NOT NULL,
              updated_at TEXT NOT NULL
            );
            CREATE TABLE person_home_members (
              home_id TEXT NOT NULL,
              person_id TEXT NOT NULL,
              is_child INTEGER NOT NULL,
              from_month TEXT,
              to_month TEXT,
              change_id TEXT NOT NULL,
              PRIMARY KEY (home_id, person_id)
            ) WITHOUT ROWID;
            CREATE TABLE user_facts_sent (
              kind TEXT NOT NULL,
              id TEXT NOT NULL,
              record TEXT NOT NULL,
              fields TEXT NOT NULL CHECK (json_valid(fields)),
              rejected INTEGER NOT NULL DEFAULT 0 CHECK (rejected IN (0, 1)),
              version INTEGER NOT NULL DEFAULT 0,
              PRIMARY KEY (kind, id)
            ) WITHOUT ROWID;
            CREATE TABLE intent_change_sets (
              id TEXT PRIMARY KEY,
              command TEXT NOT NULL,
              action TEXT NOT NULL,
              label TEXT NOT NULL,
              surface TEXT NOT NULL,
              origin TEXT NOT NULL CHECK (origin IN ('user', 'engine', 'migration')),
              group_id TEXT NOT NULL,
              session_id TEXT,
              reverts_change_set_id TEXT,
              derivations TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(derivations)),
              trace_id TEXT,
              span_id TEXT,
              created_at TEXT NOT NULL,
              change_count INTEGER NOT NULL CHECK (change_count >= 0)
            );
            CREATE TABLE intent_changes (
              id TEXT PRIMARY KEY,
              change_set_id TEXT NOT NULL,
              seq INTEGER NOT NULL CHECK (seq >= 1),
              actor TEXT NOT NULL CHECK (actor IN ('user', 'engine', 'migration')),
              target_kind TEXT NOT NULL,
              target_id TEXT NOT NULL,
              target_id2 TEXT,
              field TEXT NOT NULL,
              before TEXT CHECK (before IS NULL OR json_valid(before)),
              after TEXT CHECK (after IS NULL OR json_valid(after)),
              reason TEXT CHECK (reason IS NULL OR json_valid(reason)),
              minnex_item_id TEXT,
              person_id TEXT,
              displaced_change_id TEXT,
              reverts_change_id TEXT,
              reverted_by_change_id TEXT,
              UNIQUE (change_set_id, seq)
            );
            INSERT INTO person_homes VALUES
              ('home_a', 'person_1', 'home', 'Fjellveien 12', 59.91, 10.75, 80, '1980-01', '2010-12', 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
              ('home_removed', 'person_1', 'cabin', 'Old Cabin', 61.1, 9.2, 150, '1970-01', '1979-12', 'removed', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            INSERT INTO person_home_members VALUES
              ('home_a', 'person_2', 0, NULL, NULL, 'c1'),
              ('home_a', 'person_3', 1, '1985-05', '2003-05', 'c2'),
              ('home_removed', 'person_2', 0, NULL, NULL, 'c3');
            INSERT INTO user_facts_sent VALUES
              ('home', 'home_a', 'user_rec_home_a', '{"type":"home","label":"Fjellveien 12","from":"1980-01","to":"2010-12"}', 0, 1),
              ('home', 'home_removed', 'user_rec_stale_removed', '{"type":"cabin","label":"Old Cabin"}', 0, 1),
              ('home', 'home_stay_owner_home_removed', 'user_rec_current_removed', '{"type":"cabin","label":"Old Cabin"}', 0, 2),
              ('workplace', 'work_1', 'user_rec_work_1', '{"name":"Mill"}', 0, 1);
            INSERT INTO intent_change_sets VALUES
              ('cs_legacy_from', 'homes.update', 'homes.update', 'Home changed', 'person_page', 'user', 'grp_1', NULL, NULL, '[]', NULL, NULL, '2026-01-02T00:00:00Z', 1),
              ('cs_legacy_member', 'homes.update', 'homes.update', 'Home changed', 'person_page', 'user', 'grp_2', NULL, NULL, '[]', NULL, NULL, '2026-01-03T00:00:00Z', 1),
              ('cs_legacy_remove', 'homes.remove', 'homes.remove', 'Home removed', 'person_page', 'user', 'grp_3', NULL, NULL, '[]', NULL, NULL, '2026-01-04T00:00:00Z', 1);
            INSERT INTO intent_changes VALUES
              ('chg_from', 'cs_legacy_from', 1, 'user', 'home', 'home_a', NULL, 'from', '"1978-01"', '"1980-01"', NULL, NULL, 'person_1', NULL, NULL, NULL),
              ('chg_member', 'cs_legacy_member', 1, 'user', 'home', 'home_a', 'person_2', 'member', NULL, '{"child":false}', NULL, NULL, 'person_2', NULL, NULL, NULL),
              ('chg_remove', 'cs_legacy_remove', 1, 'user', 'home', 'home_removed', NULL, 'state', '"active"', '"removed"', NULL, NULL, 'person_1', NULL, NULL, NULL);
            """;
        command.ExecuteNonQuery();
      }

      // Run schema application (includes IntentSchema.Seed -> MigrateHomesToStays).
      using (var connection = PipelineSqlite.OpenReadWrite(dbPath))
      using (var command = connection.CreateCommand())
      {
        TestLibrarySchema.Apply(command);
        // Re-apply a second time to verify idempotency (negative duplicate-migration check).
        TestLibrarySchema.Apply(command);
      }

      using (var connection = PipelineSqlite.OpenRead(dbPath))
      {
        long Count(string sql)
        {
          using var cmd = connection.CreateCommand();
          cmd.CommandText = sql;
          return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        List<string> Rows(string sql)
        {
          using var cmd = connection.CreateCommand();
          cmd.CommandText = sql;
          var list = new List<string>();
          using var r = cmd.ExecuteReader();
          while (r.Read())
          {
            list.Add(r.GetString(0));
          }

          return list;
        }

        Require(Count("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('person_homes', 'person_home_members');") == 0,
            "Legacy person_homes and person_home_members tables must be dropped after migration.");
        Require(Rows("SELECT id || '|' || kind || '|' || label || '|' || state FROM homes ORDER BY id;")
            .SequenceEqual(new[] { "home_a|home|Fjellveien 12|active", "home_removed|cabin|Old Cabin|removed" }),
            "Every legacy home row is preserved in homes.");
        Require(Rows("SELECT home_id || '|' || person_id || '|' || coalesce(from_month, '') || '|' || coalesce(to_month, '') || '|' || state FROM home_stays ORDER BY home_id, person_id;")
            .SequenceEqual(new[]
            {
              "home_a|person_1|1980-01|2010-12|active",
              "home_a|person_2|1980-01|2010-12|active",
              "home_a|person_3|1985-05|2003-05|active",
              "home_removed|person_1|1970-01|1979-12|removed",
              "home_removed|person_2|1970-01|1979-12|removed",
            }),
            "Owner and member stays migrate losslessly with COALESCE(member, home) dates and zero duplicates.");
        Require(Rows("SELECT kind || '|' || id || '|' || record FROM user_facts_sent ORDER BY kind, id;")
            .SequenceEqual(new[]
            {
              "home|home_stay_owner_home_a|user_rec_home_a",
              "home|home_stay_owner_home_removed|user_rec_current_removed",
              "workplace|work_1|user_rec_work_1",
            }),
            "Legacy user_facts_sent home keys remap cleanly and drop stale colliding legacy rows without touching other kinds.");
        Require(Rows("SELECT target_kind || '|' || target_id || '|' || field FROM intent_changes WHERE id = 'chg_from';")
            .SequenceEqual(new[] { "home_stay|home_stay_owner_home_a|from" }),
            "Legacy home/from intent_changes rows remap cleanly to home_stay.");
      }

      // Undoing pre-migration home/from, home/member, and homes.remove change sets works cleanly after upgrade.
      var service = new IntentService(dbPath, new IntentServices(new TestIntentTargets(), new TestIdentityOperations(), new TestItemEvents(), new TestEvidence(), HostId: "host_test"));
      service.Execute(new IntentCommandRequest("undo", Array.Empty<string>(), System.Text.Json.JsonSerializer.SerializeToElement(new { changeSetId = "cs_legacy_member" }), "person_page"));
      service.Execute(new IntentCommandRequest("undo", Array.Empty<string>(), System.Text.Json.JsonSerializer.SerializeToElement(new { changeSetId = "cs_legacy_from" }), "person_page"));
      service.Execute(new IntentCommandRequest("undo", Array.Empty<string>(), System.Text.Json.JsonSerializer.SerializeToElement(new { changeSetId = "cs_legacy_remove" }), "person_page"));
      using (var connection = PipelineSqlite.OpenRead(dbPath))
      {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT from_month FROM home_stays WHERE id = 'home_stay_owner_home_a';";
        Require((string?)cmd.ExecuteScalar() == "1978-01", "Undoing a pre-migration home/from change restores the migrated owner stay.");
        cmd.CommandText = "SELECT state FROM home_stays WHERE id = 'home_stay_member_home_a_person_2';";
        Require((string?)cmd.ExecuteScalar() == "removed", "Undoing a pre-migration home/member change removes the migrated member stay.");
        cmd.CommandText = "SELECT state FROM homes WHERE id = 'home_removed';";
        Require((string?)cmd.ExecuteScalar() == "active", "Undoing a pre-migration homes.remove restores homes.state.");
        cmd.CommandText = "SELECT COUNT(*) FROM home_stays WHERE home_id = 'home_removed' AND state = 'active';";
        Require(Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 2,
            "Undoing a pre-migration homes.remove restores both owner and member stays in home_stays so readers show the residence again.");
        var restored = PeopleRegistry.Read(connection).Homes.SingleOrDefault(home => home.Id == "home_removed");
        Require(restored is not null && restored.Stays.Count == 2,
            "PeopleRegistry exposes the restored pre-migration residence and both stays after undo.");
      }
    }
    finally
    {
      if (Directory.Exists(tempRoot))
      {
        Directory.Delete(tempRoot, recursive: true);
      }
    }
  }

  private static void ANewHomeInBetweenMakesRoom()
  {
    using var library = new IntentTestLibrary();
    var owner = Person(library, "Anna");
    var coResident = Person(library, "Ben", born: "2008-01-10");
    var first = library.Run("homes.add", new { kind = "home", label = "First", from = "2000-01", stays = new[] { new { personId = coResident, from = "2008-01", to = "2026-01" } } }, new[] { owner });
    var firstHome = first.Created["homeId"]!.GetValue<string>();
    var firstOwnerStay = first.Created["stayId"]!.GetValue<string>();
    var coResidentStay = library.Scalar<string>("SELECT id FROM home_stays WHERE home_id = $h AND person_id = $p;", ("$h", firstHome), ("$p", coResident));
    var last = library.Run("homes.add", new { kind = "home", label = "Last", from = "2020-01" }, new[] { owner });
    var lastStay = last.Created["stayId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", firstOwnerStay)) == "2020-01", "A later home ends the open home stay before it for that person.");
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", coResidentStay)) == "2026-01", "MakeRoom never mutates another resident's stay.");
    library.Run("homes.add", new { kind = "cabin", label = "Cabin", from = "2011-01" }, new[] { owner });
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", firstOwnerStay)) == "2020-01", "A cabin makes no room.");

    var between = library.Run("homes.add", new { kind = "home", label = "Between", from = "2012-06", to = "2021-03" }, new[] { owner });
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", firstOwnerStay)) == "2012-06", "The home stay before ends where the new one starts; the month stays in both.");
    Require(library.Scalar<string>("SELECT from_month FROM home_stays WHERE id = $id;", ("$id", lastStay)) == "2021-03", "The home stay after starts where the new one ends.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT change_set_id) FROM intent_changes WHERE change_set_id = $id;", ("$id", between.ChangeSetId)) == 1 && between.LogIds.Count >= 10, "The new home and the moves are one change set.");
    library.Run("undo", new { changeSetId = between.ChangeSetId });
    Require(library.Scalar<string>("SELECT to_month FROM home_stays WHERE id = $id;", ("$id", firstOwnerStay)) == "2020-01" && library.Scalar<string>("SELECT from_month FROM home_stays WHERE id = $id;", ("$id", lastStay)) == "2020-01", "Undo puts the moved stays back.");
  }

  private static void SharedHomeStaysAndSuggestionsRejected()
  {
    using var library = new IntentTestLibrary();
    var owner = Person(library, "Anna");
    var partner = Person(library, "Ben");
    var friend = Person(library, "Cleo");
    var added = library.Run("homes.add", new { kind = "home", stays = new[] { new { personId = partner } } }, new[] { owner });
    var homeId = added.Created["homeId"]!.GetValue<string>();
    var partnerStay = library.Scalar<string>("SELECT id FROM home_stays WHERE home_id = $h AND person_id = $p;", ("$h", homeId), ("$p", partner));
    library.Run("homes.update", new { addStays = new[] { new { personId = friend } }, removeStays = new[] { partnerStay } }, new[] { homeId });
    Require(library.Rows("SELECT person_id FROM home_stays WHERE home_id = $h AND state = 'active' ORDER BY person_id;", ("$h", homeId)).SequenceEqual(new[] { owner, friend }.Order(StringComparer.Ordinal)), "Adding and removing individual stays updates only those stays.");
    library.Run("homes.rejectMember", targets: new[] { homeId, partner }, surface: "person_page");
    Require(library.Rows("SELECT home_id || '|' || person_id FROM person_home_rejections;").SequenceEqual(new[] { $"{homeId}|{partner}" }), "A rejected household suggestion is kept per home and person.");
    library.Fails("homes.rejectMember", null, new[] { homeId }, "targets");
  }

  private static void WorkplacesAddOfficesAndWidenOverlappingStints()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna");
    var ben = Person(library, "Ben");
    library.Fails("workplaces.add", new { type = "employer" }, null, "payload.name");
    library.Fails("workplaces.add", new { name = "Mill", type = "charity" }, null, "payload.type");
    var added = library.Run("workplaces.add", new
    {
      name = "Mill",
      offices = new object[]
      {
        new { location = new { lat = 59.9, lon = 10.7 }, radius = 100 },
        new { location = new { lat = 59.9005, lon = 10.7 } },
        new { location = new { lat = 59.95, lon = 10.8 }, kind = "cabin", label = "Company cabin" },
      },
      people = new object[] { new { personId = anna, from = "2010-01", to = "2012-12" }, new { personId = ben } },
    }, surface: "what_is_this_place");
    var workplace = added.Created["workplaceId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT name || '|' || type || '|' || state FROM workplaces;") == "Mill|employer|active", "A new workplace is an employer unless another type is chosen.");
    Require(library.Rows("SELECT radius_m || '|' || kind || '|' || coalesce(label, '') FROM workplace_sites ORDER BY latitude;").SequenceEqual(new[] { "120.0|office|", "150.0|cabin|Company cabin" }), "A place within 150 m of another is not added; a place's radius is at least 120 m.");

    library.Run("workplaces.update", new { people = new object[] { new { personId = anna, from = "2012-06", to = "2014-06" }, new { personId = anna, from = "2020-01" } } }, new[] { workplace });
    Require(library.Rows("SELECT coalesce(from_month, 'open') || '|' || coalesce(to_month, 'open') FROM workplace_stints WHERE person_id = $id ORDER BY from_month;", ("$id", anna)).SequenceEqual(new[] { "2010-01|2014-06", "2020-01|open" }), "An overlapping stint widens the stint; a separate one is added.");
    library.Run("workplaces.update", new { people = new object[] { new { personId = ben, from = "2015-01", to = "2016-01" } } }, new[] { workplace });
    Require(library.Rows("SELECT coalesce(from_month, 'open') || '|' || coalesce(to_month, 'open') FROM workplace_stints WHERE person_id = $id;", ("$id", ben)).SequenceEqual(new[] { "2015-01|open" }), "An open start is not known, so a set start replaces it; an open end stays open.");

    var stint = library.Scalar<string>("SELECT id FROM workplace_stints WHERE person_id = $id AND from_month = '2020-01';", ("$id", anna));
    library.Run("workplaces.update", new { stints = new[] { new { stintId = stint, from = "2019-01", to = "2021-01" } } }, new[] { workplace });
    Require(library.Scalar<string>("SELECT from_month || '|' || to_month FROM workplace_stints WHERE id = $id;", ("$id", stint)) == "2019-01|2021-01", "Editing a stint changes only its start and end.");
    var removed = library.Run("workplaces.update", new { removeStints = new[] { stint } }, new[] { workplace }, surface: "person_page");
    Require(library.Scalar<string>("SELECT state FROM workplace_stints WHERE id = $id;", ("$id", stint)) == "removed", "A stint is taken off.");
    Require(library.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", removed.ChangeSetId)) == "workplace.remove_stint", "It records workplace.remove_stint.");
    library.Fails("workplaces.update", new { removeStints = new[] { "workplace_stint_unknown" } }, new[] { workplace }, "payload.removeStints[0]");
    library.Run("workplaces.remove", targets: new[] { workplace });
    Require(library.Scalar<string>("SELECT state FROM workplaces;") == "removed", "A removed workplace keeps its record.");
  }

  private static void PlacesPeopleGoKeepSmallRadiiAndAreasTheirOwn()
  {
    using var library = new IntentTestLibrary();
    var bar = library.Run("venues.add", new { name = "The Pub", kind = "bar", location = new { lat = 59.91, lon = 10.74 }, radius = 150, town = "Oslo", country = "Norway" }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var cafe = library.Run("venues.add", new { name = "Café", kind = "cafe", location = new { lat = 59.92, lon = 10.75 } }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    library.Run("venues.add", new { name = "Old town", kind = "area", location = new { lat = 59.90, lon = 10.76 }, radius = 1_200 }, surface: "what_is_this_place");
    Require(library.Rows("SELECT name || '|' || kind || '|' || radius_m || '|' || created_from FROM user_places ORDER BY name;").SequenceEqual(new[] { "Café|cafe|60.0|what_is_this_place", "Old town|area|1200.0|what_is_this_place", "The Pub|bar|90.0|what_is_this_place" }), "A place people go keeps at most 90 m (60 m by default); an area keeps its size.");
    library.Fails("venues.add", new { name = "Somewhere", kind = "bar" }, null, "payload.location");
    library.Fails("venues.add", new { kind = "bar", location = new { lat = 59.9, lon = 10.7 } }, null, "payload.name");
    library.Run("venues.update", new { kind = "area", radius = 500 }, new[] { cafe });
    Require(library.Scalar<string>("SELECT kind || '|' || radius_m FROM user_places WHERE id = $id;", ("$id", cafe)) == "area|500.0", "An update can make a place an area.");
    library.Run("venues.remove", targets: new[] { bar });
    Require(library.Scalar<string>("SELECT state FROM user_places WHERE id = $id;", ("$id", bar)) == "removed", "A removed place keeps its record.");
  }

  private static void DismissalsKeepTheirCentreAndRadius()
  {
    using var library = new IntentTestLibrary();
    library.Fails("places.dismissSuggestion", new { location = new { lat = 59.9, lon = 10.7 } }, null, "payload.radius");
    library.Fails("places.dismissSuggestion", new { location = new { lat = 59.9, lon = 10.7 }, radius = 400 }, null, "payload.radius");
    var dismissal = library.Run("places.dismissSuggestion", new { location = new { lat = 59.912, lon = 10.746 }, radius = 120 }, surface: "people_page");
    Require(library.Scalar<string>("SELECT id || '|' || latitude || '|' || longitude || '|' || radius_m FROM recurring_place_dismissals;") == $"{dismissal.Created["dismissalId"]!.GetValue<string>()}|59.912|10.746|120.0", "A dismissal keeps the centre and radius it covers.");
  }

  private static string Person(IntentTestLibrary library, string name, string? born = null)
  {
    var personId = library.Run("people.create", new { name }, surface: "people_page").Created["personId"]!.GetValue<string>();
    if (born is not null)
    {
      library.Run("people.update", new { born }, new[] { personId }, surface: "person_page");
    }

    return personId;
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}

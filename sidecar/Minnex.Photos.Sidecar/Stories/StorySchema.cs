namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The tables of the time and place stories. Track files are not minnex items: a track import reads
/// them by path. Workouts (<c>activities</c>) keep permanent ids across re-reads and new sources;
/// derived rows per minnex item are keyed by <c>minnex_item_id</c> with no cascading foreign key, so
/// user intent and identity events never lose them by accident. User intent about workouts
/// (<c>item_route_intent</c>) is written only by the intent service.
/// </summary>
public static class StorySchema
{
  public static LibrarySchemaPart Part { get; } = new("stories", new[]
  {
    """
    -- One number per story sweep that each committed pass raises: a pass that worked on an older
    -- number commits nothing and its items run again, so two passes never write over each other.
    CREATE TABLE IF NOT EXISTS story_sweep_versions (
        stage_id TEXT PRIMARY KEY,
        version INTEGER NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- One distinct content of a track file a track import read (TrackFiles.Formats): a GPX, TCX, FIT or Suunto
    -- recording, a workout summary CSV or a visit timeline CSV, or a workout of Minnex Health with its route. The same
    -- bytes at two paths are one row, read once.
    CREATE TABLE IF NOT EXISTS track_files (
        file_key TEXT PRIMARY KEY,                    -- 'track_file_<SHA-256 of its bytes and those of the files read with it>'
        format TEXT NOT NULL,                         -- The format's stored name (TrackFiles.NameOf)
        size INTEGER NOT NULL CHECK (size >= 0),
        reader_version INTEGER NOT NULL,              -- A newer reader reads the content again
        read_state TEXT NOT NULL CHECK (read_state IN ('read', 'no_workout', 'failed')),
        error TEXT,                                   -- The reason only; no values from the file
        source_count INTEGER NOT NULL DEFAULT 0,
        visit_count INTEGER NOT NULL DEFAULT 0,
        read_at TEXT NOT NULL,
        read_job TEXT                                 -- The job that read it: its merge looks at what it read
    ) WITHOUT ROWID;
    """,
    """
    -- Every path that holds the content of a track file, with what decides whether it changed. A content no path
    -- holds any more is removed with its sources and visits.
    CREATE TABLE IF NOT EXISTS track_file_paths (
        path_key TEXT PRIMARY KEY,                    -- 'track_path_<hash of the full path>'
        path TEXT NOT NULL,
        file_key TEXT NOT NULL,
        size INTEGER NOT NULL CHECK (size >= 0),
        modified_time INTEGER NOT NULL,               -- UTC, 100-nanosecond ticks; a new size or time hashes the file again
        companions TEXT NOT NULL DEFAULT '',          -- Signature of the files read with it (a route file); a change reads it again
        seen_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_track_file_paths_file ON track_file_paths(file_key);",
    """
    -- One export of a workout: a recording, or one record of a file of several (a summary row, a workout of an
    -- export). merge_workouts assigns its workout.
    CREATE TABLE IF NOT EXISTS activity_sources (
        source_key TEXT PRIMARY KEY,                  -- The file key, plus '#<record>' for a file of several
        file_key TEXT NOT NULL,                       -- The track file it came from
        format TEXT NOT NULL,
        origin TEXT NOT NULL CHECK (origin IN ('device', 'converted', 'record', 'summary')),
        name TEXT NOT NULL,
        app_label TEXT NOT NULL,
        sport TEXT NOT NULL,
        start_utc TEXT NOT NULL,
        end_utc TEXT NOT NULL,
        utc_offset_minutes INTEGER NOT NULL,
        offset_source TEXT NOT NULL CHECK (offset_source IN ('recorded', 'named', 'estimated')),
        external_ids TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(external_ids)),   -- ['health:<workout id>', 'garmin:<id>', ...]
        device TEXT,                                  -- The recording device (maker and serial number), when the file names it
        recording TEXT,                               -- The device's own id of the recording
        numbers TEXT NOT NULL CHECK (json_valid(numbers)),                          -- Worked out from the file
        stated TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(stated)),               -- What the file states, in metres and bpm
        energy_kcal INTEGER,
        point_count INTEGER NOT NULL,
        route_full BLOB,
        route_simplified BLOB,
        activity_id TEXT                              -- Null until merge_workouts places it in a workout
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_activity_sources_file ON activity_sources(file_key);",
    "CREATE INDEX IF NOT EXISTS idx_activity_sources_activity ON activity_sources(activity_id);",
    "CREATE INDEX IF NOT EXISTS idx_activity_sources_start ON activity_sources(start_utc);",
    """
    -- One workout per real session; each field from the source WorkoutMerge chooses, recorded in provenance.
    CREATE TABLE IF NOT EXISTS activities (
        id TEXT PRIMARY KEY,                          -- 'activity_<guid32>', permanent
        sport TEXT NOT NULL,
        name TEXT NOT NULL,
        app_label TEXT NOT NULL,
        start_utc TEXT NOT NULL,
        end_utc TEXT NOT NULL,
        utc_offset_minutes INTEGER NOT NULL,
        local_date TEXT NOT NULL,
        duration_s INTEGER NOT NULL,
        distance_m INTEGER,
        ascent_m INTEGER,
        descent_m INTEGER,
        moving_s INTEGER,
        best_speed_mps REAL,
        ground_low_m INTEGER,
        ground_high_m INTEGER,
        heart_rate_avg INTEGER,
        heart_rate_max INTEGER,
        energy_kcal INTEGER,
        point_count INTEGER NOT NULL,
        has_route INTEGER NOT NULL CHECK (has_route IN (0, 1)),
        route_full BLOB,
        route_simplified BLOB,
        source_count INTEGER NOT NULL CHECK (source_count >= 1),
        richest_source_key TEXT NOT NULL,             -- The source of its times and route
        provenance TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(provenance)),   -- Field to {source, rule}
        updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_activities_start ON activities(start_utc);",
    "CREATE INDEX IF NOT EXISTS idx_activities_local_date ON activities(local_date);",
    """
    -- The workout each id of another export names (health:<workout id>, garmin:<id>, ...): a source that
    -- carries the id joins that workout again after its other sources are gone or its file was read anew.
    CREATE TABLE IF NOT EXISTS activity_external_ids (
        external_id TEXT PRIMARY KEY,
        activity_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_activity_external_ids_activity ON activity_external_ids(activity_id);",
    """
    -- One visit of a visit timeline: a row of a track file (a visit CSV) or a record of a location source.
    CREATE TABLE IF NOT EXISTS visits (
        id TEXT PRIMARY KEY,                          -- '<file key>#<row>', or '<location source id>#<record>'
        file_key TEXT NOT NULL,                       -- The track file, or the location source
        source_id TEXT,                               -- The location source; null for a visit of a track file
        name TEXT,
        kind TEXT,                                    -- The user's category of the visit (a Rond activity)
        arrival_utc TEXT NOT NULL,
        departure_utc TEXT NOT NULL,
        utc_offset_minutes INTEGER,
        zone_name TEXT,
        latitude REAL NOT NULL,
        longitude REAL NOT NULL,
        accuracy_m INTEGER,                           -- From the number of decimals of the position, or the source's own accuracy of it
        source_accuracy_m INTEGER,                    -- The accuracy the recording device gave (a Rond raw visit)
        radius_m INTEGER,                             -- The radius of the place the source puts the visit at
        place_key TEXT,                               -- The source's id of the place (a Google place id, a Rond place)
        semantic_type TEXT,                           -- home, work, ... as the source says
        user_confirmed INTEGER NOT NULL DEFAULT 0 CHECK (user_confirmed IN (0, 1)),  -- The user named or confirmed the place in the app
        stay_id TEXT,                                 -- The stay merge_timeline made of it
        source_app TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_visits_arrival ON visits(arrival_utc);",
    "CREATE INDEX IF NOT EXISTS idx_visits_file ON visits(file_key);",
    "CREATE INDEX IF NOT EXISTS idx_visits_source ON visits(source_id) WHERE source_id IS NOT NULL;",
    """
    -- The workout a minnex item was taken during and where on its route (link_workouts).
    CREATE TABLE IF NOT EXISTS activity_links (
        minnex_item_id TEXT PRIMARY KEY,
        activity_id TEXT NOT NULL,
        seconds_from_start REAL NOT NULL,             -- At the item's corrected time
        route_latitude REAL,                          -- Null for a workout without a route
        route_longitude REAL,
        elevation_m INTEGER,
        km_along REAL,
        edge INTEGER NOT NULL CHECK (edge IN (0, 1)), -- Outside the route's recording by more than 60 s
        clock_shift_minutes INTEGER NOT NULL,
        off_m INTEGER,                                -- The item's own GPS to the route position
        left_out INTEGER NOT NULL CHECK (left_out IN (0, 1)),
        places_item INTEGER NOT NULL CHECK (places_item IN (0, 1)),
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_activity_links_activity ON activity_links(activity_id);",
    """
    CREATE TABLE IF NOT EXISTS clock_corrections (
        activity_id TEXT NOT NULL,
        camera_model TEXT NOT NULL,
        shift_minutes INTEGER NOT NULL CHECK (shift_minutes BETWEEN -180 AND 180),
        median_at_zero_m REAL NOT NULL,
        median_at_shift_m REAL NOT NULL,
        gps_items INTEGER NOT NULL,
        placed_items INTEGER NOT NULL,
        PRIMARY KEY (activity_id, camera_model)
    ) WITHOUT ROWID;
    """,
    """
    -- User intent: a minnex item moved along a workout route by hand ('placed', at most one per item),
    -- or left out of a workout ('excluded', one per workout). The route time is what the user stated.
    CREATE TABLE IF NOT EXISTS item_route_intent (
        minnex_item_id TEXT NOT NULL,
        kind TEXT NOT NULL CHECK (kind IN ('placed', 'excluded')),
        activity_id TEXT NOT NULL,
        route_seconds REAL,
        latitude REAL CHECK (latitude IS NULL OR latitude BETWEEN -90 AND 90),
        longitude REAL CHECK (longitude IS NULL OR longitude BETWEEN -180 AND 180),
        distance_km REAL,
        elevation_m INTEGER,
        clock_shift_minutes REAL,
        change_id TEXT NOT NULL,
        PRIMARY KEY (minnex_item_id, kind, activity_id),
        CHECK (kind <> 'placed' OR (route_seconds IS NOT NULL AND latitude IS NOT NULL AND longitude IS NOT NULL))
    ) WITHOUT ROWID;
    """,
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_item_route_intent_placed ON item_route_intent(minnex_item_id) WHERE kind = 'placed';",
    "CREATE INDEX IF NOT EXISTS idx_item_route_intent_activity ON item_route_intent(activity_id, kind);",
    """
    CREATE TABLE IF NOT EXISTS trips (
        id TEXT PRIMARY KEY,                          -- 'trip_<guid32>'; kept while half its items stay
        title TEXT NOT NULL,
        first_day TEXT NOT NULL,
        last_day TEXT NOT NULL,
        days INTEGER NOT NULL,
        photo_days INTEGER NOT NULL,
        home_latitude REAL NOT NULL,
        home_longitude REAL NOT NULL,
        home_from_record INTEGER NOT NULL CHECK (home_from_record IN (0, 1)),
        path BLOB NOT NULL,                           -- Positions as int32 pairs of 1e-7 degrees
        path_m REAL NOT NULL,
        farthest_m REAL NOT NULL,
        farthest_latitude REAL NOT NULL,
        farthest_longitude REAL NOT NULL,
        countries TEXT NOT NULL CHECK (json_valid(countries)),
        places TEXT NOT NULL CHECK (json_valid(places)),
        people TEXT NOT NULL CHECK (json_valid(people)),
        temperature_min REAL,
        temperature_max REAL,
        workout_ids TEXT NOT NULL CHECK (json_valid(workout_ids)),
        event_id TEXT,
        item_count INTEGER NOT NULL,
        updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_trips_first_day ON trips(first_day);",
    """
    CREATE TABLE IF NOT EXISTS trip_items (
        minnex_item_id TEXT PRIMARY KEY,
        trip_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_trip_items_trip ON trip_items(trip_id);",
    """
    -- The last find_trips pass that looked at each trip, whether it changed the stored row or not: the facts of its photos
    -- may have changed under an unchanged row, so a trip told from its shown photos is told again.
    CREATE TABLE IF NOT EXISTS trip_examined (
        trip_id TEXT PRIMARY KEY,
        pass INTEGER NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Each located photo with a day as find_trips last read it: its position, its day and its local time when it has a
    -- time of day. A photo whose point is the same takes part in the runs of trips as it did, so a pass finds trips
    -- again only around the photos whose point changed; the home where no home record covers a month is counted from
    -- the points by their cells of 0.05° × 0.1°.
    CREATE TABLE IF NOT EXISTS trip_points (
        minnex_item_id TEXT PRIMARY KEY,
        cell_latitude INTEGER NOT NULL,               -- Latitude × 20, rounded half up
        cell_longitude INTEGER NOT NULL,              -- Longitude × 10, rounded half up
        day INTEGER NOT NULL,                         -- Days since 0001-01-01 of its local day
        latitude REAL NOT NULL,
        longitude REAL NOT NULL,
        ticks INTEGER                                 -- Its local time in 100-nanosecond ticks; null without a time of day
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_trip_points_cell ON trip_points(cell_latitude, cell_longitude, day);",
    """
    -- What the last find_trips pass found the trips with: the user's own person, the home country, the home records of
    -- the user's own person and the home found from the photos where no record covers a month. A pass finds the trips
    -- again over the months whose home differs, and over every day when the user or the home country differs.
    CREATE TABLE IF NOT EXISTS trip_sweep_state (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        me_person_id TEXT,
        home_country TEXT,
        homes TEXT NOT NULL CHECK (json_valid(homes)),  -- [{ latitude, longitude, from, to }], from and to the first day of their months
        fallback_latitude REAL,
        fallback_longitude REAL
    );
    """,
    """
    -- The photos with a point or a trip that left the library since find_trips last read them (an undone import took
    -- them out, or they were copies merged into another photo), with the trip each was in. Their points stay until the
    -- next pass, which finds the trips again around those points and in those trips, forgets the points and the rows.
    CREATE TABLE IF NOT EXISTS trip_gone_items (
        minnex_item_id TEXT PRIMARY KEY,
        trip_id TEXT
    ) WITHOUT ROWID;
    """,
    """
    -- Named days of a country, a religion or the seasons from the calendar data shipped with the
    -- application. The seasons are also computed; a row here adds to them.
    CREATE TABLE IF NOT EXISTS calendar_days (
        date TEXT NOT NULL,
        name TEXT NOT NULL,
        kind TEXT NOT NULL CHECK (kind IN ('public', 'observance', 'tradition', 'flag', 'religious', 'school', 'season')),
        country TEXT NOT NULL DEFAULT '',             -- ISO 3166-1 alpha-2, or '' for none
        religion TEXT NOT NULL DEFAULT '',            -- '' for none
        PRIMARY KEY (date, kind, name, country, religion)
    ) WITHOUT ROWID;
    """,
    """
    -- What the library knows about one local date: its chapter, trip day, counts and caption (summarize_days).
    CREATE TABLE IF NOT EXISTS day_summaries (
        date TEXT PRIMARY KEY,
        chapter_kind TEXT NOT NULL CHECK (chapter_kind IN ('trip', 'event', 'stay', 'everyday')),
        chapter_key TEXT NOT NULL,
        chapter_id TEXT NOT NULL,
        trip_id TEXT,
        trip_day INTEGER,
        exact_count INTEGER NOT NULL,
        rough_count INTEGER NOT NULL,
        caption TEXT NOT NULL CHECK (json_valid(caption)),
        day_key TEXT NOT NULL,                        -- The day's own chapter key without trips, before short stays fold into the month
        day_title TEXT,
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_day_summaries_chapter ON day_summaries(chapter_id);",
    """
    -- The day each minnex item was last counted on by summarize_days, so a changed time updates both days.
    CREATE TABLE IF NOT EXISTS item_days (
        minnex_item_id TEXT PRIMARY KEY,
        date TEXT NOT NULL,
        rough INTEGER NOT NULL CHECK (rough IN (0, 1)),   -- Counted on the representative day of a rough date
        located INTEGER NOT NULL CHECK (located IN (0, 1)),
        video INTEGER NOT NULL CHECK (video IN (0, 1))
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_days_date ON item_days(date);",
    """
    -- What the caption of each day read beyond its photos when summarize_days last made it: the places its photos count
    -- their special days by, the people in its photos (hidden ones too), the workouts its photos were taken during, the
    -- title of its trip, and a hash of what the library gave for them then. A pass makes a day again when its inputs give
    -- another hash now, so a change of people, dates, homes or calendars remakes only the days whose captions read it.
    CREATE TABLE IF NOT EXISTS day_caption_inputs (
        date TEXT PRIMARY KEY,
        places TEXT NOT NULL CHECK (json_valid(places)),        -- ['<country>|<subdivision>'], each empty when not known
        people TEXT NOT NULL CHECK (json_valid(people)),        -- Person ids
        workouts TEXT NOT NULL CHECK (json_valid(workouts)),    -- Workout ids
        trip_title TEXT,
        library_hash TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- A hash of every input of the library the day captions read (calendar settings and rows, the user's homes, the
    -- people and their dates, the workouts) as the last summarize_days pass found it: a pass that finds the same reads no
    -- day's inputs again.
    CREATE TABLE IF NOT EXISTS day_sweep_state (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        library_hash TEXT NOT NULL
    );
    """,
    """
    -- A cell day whose lookup brought no weather: the last failure, so an item can say why it has none yet, and when the
    -- weather retry asks for it again (WeatherRetryRows). A cell day the service answers leaves it.
    CREATE TABLE IF NOT EXISTS weather_cell_day_retries (
        latitude_steps INTEGER NOT NULL,
        longitude_steps INTEGER NOT NULL,
        date TEXT NOT NULL,
        failure TEXT NOT NULL CHECK (failure IN ('unreachable', 'rate_limited', 'bad_request', 'no_data', 'status', 'not_sent')),
        status_code INTEGER,
        tries INTEGER NOT NULL CHECK (tries >= 0),    -- Failed tries in a row that came when it was due; 0 when none was sent yet
        tried_at TEXT NOT NULL,
        due_at TEXT NOT NULL,                         -- UTC, round-trip format: a retry round asks for it from then
        PRIMARY KEY (latitude_steps, longitude_steps, date)
    ) WITHOUT ROWID;
    """,
    """
    -- The cell day a minnex item's weather waits for while the item is in the library and its weather says the service
    -- was not reached, and when the weather retry asks for the item: when its cell day is due, or at once when another
    -- lookup brought that cell day in.
    CREATE TABLE IF NOT EXISTS item_weather_waits (
        minnex_item_id TEXT PRIMARY KEY,
        latitude_steps INTEGER NOT NULL,
        longitude_steps INTEGER NOT NULL,
        date TEXT NOT NULL,
        due_at TEXT NOT NULL                          -- UTC, round-trip format
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_weather_waits_cell_day ON item_weather_waits(latitude_steps, longitude_steps, date);",
    "CREATE INDEX IF NOT EXISTS idx_item_weather_waits_due ON item_weather_waits(due_at);",
    """
    -- What the latest weather lookup that sent a request knew of the service, and from when a weather retry round may
    -- make a job (WeatherServiceReach): while lookups find no service the rounds wait longer each time, and an answer
    -- ends the wait. One row at most.
    CREATE TABLE IF NOT EXISTS weather_service_reach (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        tries INTEGER NOT NULL CHECK (tries >= 0),    -- Lookups in a row that found no service when the rounds were due; 0 after an answer
        known_at TEXT NOT NULL,                       -- UTC, round-trip format: when the latest lookup was answered or found no service
        due_at TEXT NOT NULL                          -- UTC, round-trip format: no retry round makes a job before then
    );
    """,
    """
    -- The weather of one minnex item (weather_reading), or the state that says why it has none.
    CREATE TABLE IF NOT EXISTS item_weather (
        minnex_item_id TEXT PRIMARY KEY,
        state TEXT NOT NULL CHECK (state IN ('hour', 'day', 'no_date', 'rough_date', 'no_location', 'off', 'pending', 'unreachable', 'no_data')),
        weather_key TEXT,
        location_source TEXT CHECK (location_source IS NULL OR location_source IN ('user', 'gps', 'route', 'inferred', 'place', 'nearby')),
        inferred_kind TEXT CHECK (inferred_kind IS NULL OR inferred_kind IN ('route', 'copy', 'timeline', 'visit', 'nearby', 'coarse_timeline')),
        latitude REAL,
        longitude REAL,
        reading TEXT CHECK (reading IS NULL OR json_valid(reading)),
        temperature REAL,                             -- The hour's temperature, for captions and trips
        sky TEXT,                                     -- The hour's or day's condition: clear, cloudy, fog, rain, snow, thunder, unknown
        stage_version INTEGER NOT NULL,
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_weather_state ON item_weather(state);",
    // The temperature and sky of the items that have them, apart from their readings: what trips and day captions read
    // of many items at once.
    "CREATE INDEX IF NOT EXISTS idx_item_weather_caption ON item_weather(minnex_item_id, temperature, sky) WHERE temperature IS NOT NULL OR sky IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS activity_weather (
        activity_id TEXT PRIMARY KEY,
        latitude_steps INTEGER NOT NULL,
        longitude_steps INTEGER NOT NULL,
        reading TEXT NOT NULL CHECK (json_valid(reading)),
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  });
}

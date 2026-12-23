namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tables of exports: an export is a request to write the files of a set of photos to a target folder, and each
/// of its file rows names one file to write there, with the folder and name it gets. The rows are written before the
/// export job is made, and the job's work items mark them written. A rerun of the job finds them by the export id in
/// its job parameters and by the item number, so no row names a job.
/// </summary>
internal static class ExportSchema
{
  public static LibrarySchemaPart Part { get; } = new("export", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS exports (
            id TEXT PRIMARY KEY,                     -- 'export_<guid32>'
            target_folder TEXT NOT NULL,
            settings TEXT NOT NULL CHECK (json_valid(settings)),  -- The request body, with folder as stored
            item_count INTEGER NOT NULL DEFAULT 0,
            file_count INTEGER NOT NULL DEFAULT 0,
            total_bytes INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL
    );
    """,
    """
    -- One file an export writes. item_index is the number of the photo in the export, equal to the item_index of
    -- its work item; seq numbers the files of the photo from 0: for each of its folders in order, the file of the
    -- visual copy, the other file of its pair, and its edited versions. Each file is written with its sidecar
    -- <file_name>.xmp beside it, which has no row of its own.
    CREATE TABLE IF NOT EXISTS export_files (
            export_id TEXT NOT NULL REFERENCES exports(id) ON DELETE CASCADE,
            item_index INTEGER NOT NULL CHECK (item_index >= 0),
            seq INTEGER NOT NULL CHECK (seq >= 0),
            minnex_item_id TEXT NOT NULL,
            role TEXT NOT NULL CHECK (role IN ('visual', 'pair', 'edited')),
            file_copy_id TEXT,
            derivative_id TEXT,
            relative_folder TEXT NOT NULL,           -- '/' separators, '' at the root
            file_name TEXT NOT NULL,                 -- With extension, and with the suffix when another file of the export has the same name in the folder
            bytes INTEGER NOT NULL CHECK (bytes >= 0),
            -- The albums of a photo written once for all of them, which its sidecar records: a JSON array of
            -- { "name", "folders" } in the order of the album list; NULL for a photo not written once.
            albums TEXT CHECK (albums IS NULL OR json_valid(albums)),
            state TEXT NOT NULL DEFAULT 'planned' CHECK (state IN ('planned', 'written')),
            written_at TEXT,
            CHECK ((file_copy_id IS NULL) <> (derivative_id IS NULL)),
            CHECK (derivative_id IS NULL OR role = 'edited'),
            PRIMARY KEY (export_id, item_index, seq)
    ) WITHOUT ROWID;
    """,
  });
}

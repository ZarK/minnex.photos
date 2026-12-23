using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class FitReaderTests
{
  /// <summary>
  /// A synthetic FIT activity built byte by byte: a file_id, a record definition with a developer field, three
  /// records, an indoor record with invalid position values, a record with a compressed timestamp header, and a
  /// big-endian session. The expected values below are what the fitdecode reference decoder reads from these bytes.
  /// </summary>
  private const string SyntheticActivity =
      "DiBUCN0AAAAuRklUdRRAAAAAAAQAAQABAoQCAoQEBIYABAEAMQwAib1AYQAAFAAG/QSGAASFAQSFAgKEAwECBQSGAQACAAEAib1Aq6qqKsdxHAe4C3gAAAAABwABCom9QPjBqirHcRwHvgt9uBUAAAcAARSJvUBF2aoqx3EcB8QL/3ArAAAHAAEeib1A////f////3///4L/////BwBCAAAUAAMABIUBBIVOBIbDkvCqKsdxHAfKCwAAQwABABIIBQEABgEAAgSGBwSGCQSGFgKEEAECEQECAwIIQL2JAAAAiLgAAEEoAAx8g1t1";

  public static void Run()
  {
    ReadsRecordsAsTheReferenceDecoderDoes();
    ReadsTheSessionOfEitherByteOrder();
    RefusesFilesThatAreNotFit();
  }

  private static double Degrees(int semicircles) => semicircles * 180.0 / 2_147_483_648.0;

  private static void ReadsRecordsAsTheReferenceDecoderDoes()
  {
    var parsed = FitReader.Read(Convert.FromBase64String(SyntheticActivity));
    Equal(parsed.Points.Count, 5, "Every record message is a point.");
    var start = Utc(2024, 6, 1, 8);
    Check(parsed.Points.Select(point => point.Utc).SequenceEqual([start, start.AddSeconds(10), start.AddSeconds(20), start.AddSeconds(30), start.AddSeconds(35)]), "Times count from the FIT epoch; the compressed header gives 08:00:35.");
    Near(parsed.Points[0].Latitude!.Value, Degrees(715_827_883), 1e-12, "Latitude converts from semicircles.");
    Near(parsed.Points[4].Latitude!.Value, Degrees(715_845_778), 1e-12, "The compressed-header record keeps its position.");
    Near(parsed.Points[0].Longitude!.Value, Degrees(119_304_647), 1e-12, "Longitude converts from semicircles.");
    Near(parsed.Points[1].Elevation!.Value, 101.2, 1e-9, "Altitude is ÷ 5 − 500.");
    Near(parsed.Points[4].Elevation!.Value, 103.6, 1e-9, "Enhanced altitude is read the same way.");
    Check(parsed.Points[0].HeartRate == 120 && parsed.Points[1].HeartRate == 125 && parsed.Points[2].HeartRate is null && parsed.Points[3].HeartRate == 130, "Heart rates are read; 0xFF is no value.");
    Check(parsed.Points[1].RecordedDistance == 55.6 && parsed.Points[3].RecordedDistance is null, "Distance is in hundredths of a metre; the invalid value is none.");
    Check(!parsed.Points[3].HasPosition && parsed.Points[3].Elevation is null, "An indoor record has no position and no altitude.");
  }

  private static void ReadsTheSessionOfEitherByteOrder()
  {
    var parsed = FitReader.Read(Convert.FromBase64String(SyntheticActivity));
    Equal(parsed.SportText, "cycling mountain", "The session's sport and sub-sport are the sport text.");
    var session = parsed.Session!;
    Check(session.StartUtc == Utc(2024, 6, 1, 8) && session.ElapsedSeconds == 35 && session.TotalDistance == 166.8 && session.TotalAscent == 12, "The big-endian session's totals are read.");
    Check(session.AverageHeartRate == 124 && session.MaximumHeartRate == 131, "The session's heart rates are read.");
    Equal(parsed.Sport, "mountain biking", "The session's sport and sub-sport name the structured sport.");
    var numbers = WorkoutSummarizer.Summarize(parsed, "ride")!;
    Check(numbers.Sport == "mountain biking" && numbers.DistanceMetres == 167 && numbers.AscentMetres == 12 && numbers.PointCount == 5, "The session's stated totals win in the workout's numbers.");
  }

  private static void RefusesFilesThatAreNotFit()
  {
    Throws<FormatException>(() => FitReader.Read("<gpx></gpx>"u8), "A file without the FIT header is refused.");
    var truncated = Convert.FromBase64String(SyntheticActivity)[..140];
    Check(FitReader.Read(truncated).Points.Count == 3, "A truncated file keeps the records before the cut.");
  }
}

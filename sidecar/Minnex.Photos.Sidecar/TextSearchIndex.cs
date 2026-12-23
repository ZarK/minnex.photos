namespace Minnex.Photos.Sidecar;

/// <summary>
/// A shared value of rows for <see cref="TextSearchIndex"/> (a postcode, a post town, a
/// municipality): which value each row has (negative for none) and the tokens of each value.
/// </summary>
internal sealed record SearchField(int ValueCount, Func<int, int> ValueOf, int[] ValueTokenStart, int[] ValueTokens);

/// <summary>
/// Word search over rows of lower-case parts (tokens): every word must be inside a part of the row
/// (its own parts or those of its field values). A word scores 3 when it is a whole part, 2 when a
/// part starts with it, 1 when it is inside a part. Matching rows come in row order. The rows of the
/// word with the fewest candidates are read from an inverted index and checked against the other
/// words; when every word is common, the rows are scanned in order, which reaches the hit limit soon.
/// </summary>
internal sealed class TextSearchIndex
{
  private readonly int rowCount;
  private readonly string[] tokens;
  private readonly int[] rowTokenStart;
  private readonly int[] rowTokens;
  private readonly int[] postingStart;
  private readonly int[] postingRows;
  private readonly SearchField[] fields;
  private readonly int[][] fieldRowStart;
  private readonly int[][] fieldRows;

  public TextSearchIndex(int rowCount, string[] tokens, int[] rowTokenStart, int[] rowTokens, IReadOnlyList<SearchField> fields)
  {
    this.rowCount = rowCount;
    this.tokens = tokens;
    this.rowTokenStart = rowTokenStart;
    this.rowTokens = rowTokens;
    this.fields = [.. fields];
    (postingStart, postingRows) = Transpose(tokens.Length, rowCount, rowTokenStart, rowTokens);
    fieldRowStart = new int[this.fields.Length][];
    fieldRows = new int[this.fields.Length][];
    for (var f = 0; f < this.fields.Length; f++)
    {
      var field = this.fields[f];
      var values = new int[rowCount];
      var valueStart = new int[rowCount + 1];
      var n = 0;
      for (var row = 0; row < rowCount; row++)
      {
        valueStart[row] = n;
        if (field.ValueOf(row) is var value and >= 0)
        {
          values[n++] = value;
        }
      }

      valueStart[rowCount] = n;
      (fieldRowStart[f], fieldRows[f]) = Transpose(field.ValueCount, rowCount, valueStart, values);
    }
  }

  /// <summary>The matching rows with their score, in row order, at most <paramref name="hitLimit"/>.</summary>
  public List<(int Row, int Score)> Search(IReadOnlyList<string> words, int hitLimit)
  {
    var hits = new List<(int Row, int Score)>();
    if (words.Count == 0 || hitLimit <= 0)
    {
      return hits;
    }

    var matches = words.Select(Match).ToArray();
    var rarest = matches.MinBy(match => match.Candidates)!;
    if (rarest.Candidates == 0)
    {
      return hits;
    }

    if (rarest.Candidates <= rowCount / 8)
    {
      var candidates = new List<int>((int)rarest.Candidates);
      for (var t = 0; t < tokens.Length; t++)
      {
        if (rarest.TokenLevel[t] > 0)
        {
          candidates.AddRange(Range(postingRows, postingStart, t));
        }
      }

      for (var f = 0; f < fields.Length; f++)
      {
        for (var v = 0; v < fields[f].ValueCount; v++)
        {
          if (rarest.FieldLevel[f][v] > 0)
          {
            candidates.AddRange(Range(fieldRows[f], fieldRowStart[f], v));
          }
        }
      }

      candidates.Sort();
      var last = -1;
      foreach (var row in candidates)
      {
        if (row != last && Score(matches, row) is > 0 and var score)
        {
          hits.Add((row, score));
          if (hits.Count >= hitLimit)
          {
            break;
          }
        }

        last = row;
      }

      return hits;
    }

    for (var row = 0; row < rowCount && hits.Count < hitLimit; row++)
    {
      if (Score(matches, row) is > 0 and var score)
      {
        hits.Add((row, score));
      }
    }

    return hits;
  }

  // The sum of the words' levels in the row; 0 when a word is not in it.
  private int Score(WordMatch[] matches, int row)
  {
    var score = 0;
    foreach (var match in matches)
    {
      var level = 0;
      for (var f = 0; f < fields.Length && level < 3; f++)
      {
        if (fields[f].ValueOf(row) is var value and >= 0)
        {
          level = Math.Max(level, match.FieldLevel[f][value]);
        }
      }

      for (var i = rowTokenStart[row]; i < rowTokenStart[row + 1] && level < 3; i++)
      {
        level = Math.Max(level, match.TokenLevel[rowTokens[i]]);
      }

      if (level == 0)
      {
        return 0;
      }

      score += level;
    }

    return score;
  }

  private WordMatch Match(string word)
  {
    long candidates = 0;
    var tokenLevel = new byte[tokens.Length];
    for (var t = 0; t < tokens.Length; t++)
    {
      var token = tokens[t];
      tokenLevel[t] = token.Length == word.Length ? (token == word ? (byte)3 : (byte)0)
              : token.StartsWith(word, StringComparison.Ordinal) ? (byte)2
              : token.Contains(word, StringComparison.Ordinal) ? (byte)1
              : (byte)0;
      if (tokenLevel[t] > 0)
      {
        candidates += postingStart[t + 1] - postingStart[t];
      }
    }

    var fieldLevel = new byte[fields.Length][];
    for (var f = 0; f < fields.Length; f++)
    {
      var field = fields[f];
      fieldLevel[f] = new byte[field.ValueCount];
      for (var v = 0; v < field.ValueCount; v++)
      {
        for (var i = field.ValueTokenStart[v]; i < field.ValueTokenStart[v + 1]; i++)
        {
          fieldLevel[f][v] = Math.Max(fieldLevel[f][v], tokenLevel[field.ValueTokens[i]]);
        }

        if (fieldLevel[f][v] > 0)
        {
          candidates += fieldRowStart[f][v + 1] - fieldRowStart[f][v];
        }
      }
    }

    return new WordMatch(tokenLevel, fieldLevel, candidates);
  }

  private static ReadOnlySpan<int> Range(int[] values, int[] start, int index) => values.AsSpan(start[index], start[index + 1] - start[index]);

  // An inverted index: for each key, the rows that have it, in row order.
  private static (int[] Start, int[] Rows) Transpose(int keyCount, int rowCount, int[] rowKeyStart, int[] rowKeys)
  {
    var start = new int[keyCount + 1];
    for (var i = 0; i < rowKeyStart[rowCount]; i++)
    {
      start[rowKeys[i] + 1]++;
    }

    for (var k = 0; k < keyCount; k++)
    {
      start[k + 1] += start[k];
    }

    var rows = new int[start[keyCount]];
    var next = start[..keyCount];
    for (var row = 0; row < rowCount; row++)
    {
      for (var i = rowKeyStart[row]; i < rowKeyStart[row + 1]; i++)
      {
        rows[next[rowKeys[i]]++] = row;
      }
    }

    return (start, rows);
  }

  private sealed record WordMatch(byte[] TokenLevel, byte[][] FieldLevel, long Candidates);
}

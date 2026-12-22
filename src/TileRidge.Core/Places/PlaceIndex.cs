using System.Globalization;
using System.IO.Compression;
using System.Text;
using Mapsui;
using TileRidge.Geo;

namespace TileRidge.Places;

/// <summary>Somewhere with a name: a city, a town, or a landmark somebody wrote down.</summary>
/// <param name="Name">As it is written locally, which may not be in the Latin alphabet.</param>
/// <param name="AsciiName">The same name in plain ASCII, which is what typing is matched against.</param>
/// <param name="Country">ISO 3166-1 alpha-2, or empty.</param>
/// <param name="Population">0 where it is not a settlement, or is not known.</param>
public readonly record struct Place(
    string Name, string AsciiName, string Country, double Latitude, double Longitude, long Population)
{
    /// <summary>Where it is, in world Web Mercator.</summary>
    public MPoint ToMercator() => GeoJson.ToMercator(Longitude, Latitude);

    public string Describe() => Country.Length == 0 ? Name : $"{Name}, {Country}";
}

/// <summary>
/// A list of places that can be searched by typing, and the file format it is kept in.
///
/// It is a flat array searched in order rather than a tree. Thirty-odd thousand places is small
/// enough that a scan with an early exit beats anything cleverer, and it has to run on the
/// browser's single thread where allocating an index would cost more than it saves. The list is
/// sorted biggest first when it is baked, so a prefix search can stop as soon as it has enough
/// and the answers come out in the order a person probably meant them.
///
/// The format is deliberately plain: a magic number, a version, the credit line the data's
/// licence requires, and then one record per place. It is written gzipped, which roughly halves
/// it; what matters on the web is the download rather than the parse.
/// </summary>
public sealed class PlaceIndex
{
    private readonly Place[] _places;

    /// <summary>The credit the data's licence requires. Shown by anything displaying results.</summary>
    public string Attribution { get; }

    public const string GeoNamesAttribution =
        "Place names © GeoNames, CC BY 4.0 (geonames.org)";

    private const uint Magic = 0x4C50_474D;      // "MGPL"
    private const int Version = 1;

    public PlaceIndex(IEnumerable<Place> places, string attribution = "")
    {
        _places = places.ToArray();
        Attribution = attribution;
    }

    /// <summary>
    /// A copy with more places in front of the rest.
    ///
    /// Used to put the curated landmarks — Mount Rainier, Moraine Lake, the baked Amsterdam
    /// district — ahead of thirty thousand towns. None of them is a settlement, so none is in
    /// GeoNames, and a search box without them would have lost the views the samples were built
    /// around.
    /// </summary>
    public PlaceIndex With(IEnumerable<Place> first)
        => new([.. first, .. _places], Attribution);

    public int Count => _places.Length;
    public IReadOnlyList<Place> All => _places;

    /// <summary>
    /// The places whose name begins with, or contains, what has been typed.
    ///
    /// Matching ignores case and accents, so "sao paulo" finds "São Paulo" and "zurich" finds
    /// "Zürich" — which is the whole point of a search box on a map, where the person typing
    /// usually cannot produce the characters the name is spelled with.
    ///
    /// A name that starts with the query comes before one that merely contains it; within each,
    /// the bigger place comes first.
    /// </summary>
    public IReadOnlyList<Place> Search(string query, int limit = 12)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0) return [];
        var needle = Fold(query.Trim());
        if (needle.Length == 0) return [];

        var starts = new List<Place>(limit);
        var contains = new List<Place>(limit);

        foreach (var p in _places)
        {
            var hay = Fold(p.AsciiName);
            if (hay.StartsWith(needle, StringComparison.Ordinal))
            {
                starts.Add(p);
                // The list is in population order, so the first `limit` prefix matches are the
                // best `limit` prefix matches and nothing later can displace them.
                if (starts.Count >= limit) break;
            }
            else if (contains.Count < limit && hay.Contains(needle, StringComparison.Ordinal))
            {
                contains.Add(p);
            }
        }

        if (starts.Count >= limit) return starts;
        starts.AddRange(contains.Take(limit - starts.Count));
        return starts;
    }

    /// <summary>
    /// Lower case, with accents stripped.
    ///
    /// Done by hand over the Latin-1 range rather than through normalisation, because
    /// <c>String.Normalize</c> needs ICU, and the browser runtime is routinely built without it —
    /// where it throws rather than returning something unhelpful.
    /// </summary>
    public static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var raw in s)
        {
            var c = char.ToLowerInvariant(raw);
            sb.Append(c switch
            {
                'á' or 'à' or 'â' or 'ä' or 'ã' or 'å' or 'ā' or 'ă' or 'ą' => 'a',
                'ç' or 'ć' or 'č' => 'c',
                'é' or 'è' or 'ê' or 'ë' or 'ē' or 'ę' or 'ě' => 'e',
                'í' or 'ì' or 'î' or 'ï' or 'ī' => 'i',
                'ñ' or 'ń' or 'ň' => 'n',
                'ó' or 'ò' or 'ô' or 'ö' or 'õ' or 'ø' or 'ō' => 'o',
                'ś' or 'š' or 'ş' => 's',
                'ú' or 'ù' or 'û' or 'ü' or 'ū' or 'ů' => 'u',
                'ý' or 'ÿ' => 'y',
                'ž' or 'ź' or 'ż' => 'z',
                'ß' => 's',
                _ => c,
            });
        }
        return sb.ToString();
    }

    /// <summary>Reads an index, gzipped or not.</summary>
    public static PlaceIndex Load(Stream stream)
    {
        // Sniffed rather than told: the file ships gzipped, but a caller holding an unpacked one
        // should not have to know which it has.
        var first = stream.ReadByte();
        var second = stream.ReadByte();
        if (first < 0 || second < 0) throw new EndOfStreamException("the place file is empty");

        var head = new MemoryStream([(byte)first, (byte)second]);
        Stream body = new ConcatStream(head, stream);
        if (first == 0x1f && second == 0x8b) body = new GZipStream(body, CompressionMode.Decompress);

        using var reader = new BinaryReader(body, Encoding.UTF8, leaveOpen: false);
        if (reader.ReadUInt32() != Magic) throw new FormatException("not a place file");
        var version = reader.ReadInt32();
        if (version != Version) throw new FormatException($"place file version {version} is not supported");
        var attribution = reader.ReadString();
        var count = reader.ReadInt32();
        if (count < 0 || count > 20_000_000) throw new FormatException($"implausible place count {count}");

        var places = new Place[count];
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            var ascii = reader.ReadString();
            var country = reader.ReadString();
            var lat = reader.ReadSingle();
            var lon = reader.ReadSingle();
            var population = reader.ReadUInt32();
            places[i] = new Place(name, ascii, country, lat, lon, population);
        }
        return new PlaceIndex(places, attribution);
    }

    public static void Write(Stream stream, IEnumerable<Place> places, string attribution)
    {
        var list = places as IReadOnlyList<Place> ?? places.ToArray();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(attribution);
        writer.Write(list.Count);
        foreach (var p in list)
        {
            writer.Write(p.Name);
            // Repeated rather than derived: folding is this library's own idea of what a plain
            // spelling is, and the dump's own ASCII name is better than anything guessed here.
            writer.Write(p.AsciiName);
            writer.Write(p.Country);
            writer.Write((float)p.Latitude);
            writer.Write((float)p.Longitude);
            writer.Write((uint)Math.Clamp(p.Population, 0, uint.MaxValue));
        }
    }

    /// <summary>Reads one stream to its end and then the next. Used to put back the sniffed bytes.</summary>
    private sealed class ConcatStream(Stream first, Stream second) : Stream
    {
        private bool _firstDone;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_firstDone)
            {
                var n = first.Read(buffer, offset, count);
                if (n > 0) return n;
                _firstDone = true;
            }
            return second.Read(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { first.Dispose(); second.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

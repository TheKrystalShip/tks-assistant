using System.Collections.Frozen;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// A Latin letter without its accents, lowercased: what two spellings of a name share. A table of the
/// Latin blocks' letters (Latin-1 Supplement, Latin Extended-A and -B, Latin Extended Additional) drawn
/// from their Unicode decompositions, with the letters that have none (ø, ł, đ, æ, œ, ß, þ) folded the way
/// they are written without them. It needs no culture data, so a host without ICU folds as one with it does.
/// </summary>
internal static class LatinFold
{
    private const string From =
        "ÀÁÂÃÄÅÇÈÉÊËÌÍÎÏÐÑÒÓÔÕÖØÙÚÛÜÝàáâãäåçèéêëìíîïðñòóôõöøùúûüýÿĀāĂăĄąĆ"
        + "ćĈĉĊċČčĎďĐđĒēĔĕĖėĘęĚěĜĝĞğĠġĢģĤĥĦħĨĩĪīĬĭĮįİıĴĵĶķĸĹĺĻļĽľĿŀŁłŃńŅņŇň"
        + "ŉŌōŎŏŐőŔŕŖŗŘřŚśŜŝŞşŠšŢţŤťŨũŪūŬŭŮůŰűŲųŴŵŶŷŸŹźŻżŽžƠơƯưǍǎǏǐǑǒǓǔǕǖǗǘ"
        + "ǙǚǛǜǞǟǠǡǦǧǨǩǪǫǬǭǰǴǵǸǹǺǻȀȁȂȃȄȅȆȇȈȉȊȋȌȍȎȏȐȑȒȓȔȕȖȗȘșȚțȞȟȦȧȨȩȪȫȬȭȮȯȰ"
        + "ȱȲȳḀḁḂḃḄḅḆḇḈḉḊḋḌḍḎḏḐḑḒḓḔḕḖḗḘḙḚḛḜḝḞḟḠḡḢḣḤḥḦḧḨḩḪḫḬḭḮḯḰḱḲḳḴḵḶḷḸḹḺḻḼ"
        + "ḽḾḿṀṁṂṃṄṅṆṇṈṉṊṋṌṍṎṏṐṑṒṓṔṕṖṗṘṙṚṛṜṝṞṟṠṡṢṣṤṥṦṧṨṩṪṫṬṭṮṯṰṱṲṳṴṵṶṷṸṹṺṻṼ"
        + "ṽṾṿẀẁẂẃẄẅẆẇẈẉẊẋẌẍẎẏẐẑẒẓẔẕẖẗẘẙẠạẢảẤấẦầẨẩẪẫẬậẮắẰằẲẳẴẵẶặẸẹẺẻẼẽẾếỀềỂ"
        + "ểỄễỆệỈỉỊịỌọỎỏỐốỒồỔổỖỗỘộỚớỜờỞởỠỡỢợỤụỦủỨứỪừỬửỮữỰựỲỳỴỵỶỷỸỹ";

    private const string To =
        "aaaaaaceeeeiiiidnoooooouuuuyaaaaaaceeeeiiiidnoooooouuuuyyaaaaaac"
        + "cccccccddddeeeeeeeeeegggggggghhhhiiiiiiiiiijjkkkllllllllllnnnnnn"
        + "noooooorrrrrrssssssssttttuuuuuuuuuuuuwwyyyzzzzzzoouuaaiioouuuuuu"
        + "uuuuaaaaggkkoooojggnnaaaaaaeeeeiiiioooorrrruuuusstthhaaeeooooooo"
        + "oyyaabbbbbbccddddddddddeeeeeeeeeeffgghhhhhhhhhhiiiikkkkkklllllll"
        + "lmmmmmmnnnnnnnnoooooooopppprrrrrrrrssssssssssttttttttuuuuuuuuuuv"
        + "vvvwwwwwwwwwwxxxxyyzzzzzzhtwyaaaaaaaaaaaaaaaaaaaaaaaaeeeeeeeeeee"
        + "eeeeeiiiioooooooooooooooooooooooouuuuuuuuuuuuuuyyyyyyyy";

    private static readonly FrozenDictionary<char, string> Table = Build();

    /// <summary>The folded form of <paramref name="c"/>, or null when the table does not hold it.</summary>
    public static string? Of(char c) => c < '\u00C0' ? null : Table.GetValueOrDefault(c);

    private static FrozenDictionary<char, string> Build()
    {
        var table = new Dictionary<char, string>();
        for (var i = 0; i < From.Length; i++)
            table[From[i]] = To[i].ToString();
        foreach (var (letter, folded) in new[]
        {
            ('Æ', "ae"), ('æ', "ae"), ('Œ', "oe"), ('œ', "oe"),
            ('ß', "ss"), ('ẞ', "ss"), ('Þ', "th"), ('þ', "th"),
        })
            table[letter] = folded;
        return table.ToFrozenDictionary();
    }
}

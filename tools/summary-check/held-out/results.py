"""Writes results/ of the held-out conversations: long pages and papers, made up from fixed seeds.

    python3 -I results.py
"""
import pathlib
import random

OUT = pathlib.Path(__file__).resolve().parent / "results"
WORDS = "Alba Brisa Cala Dama Estel Faro Gavina Horta Illa Jonc Lluna Marina Neu Onada Pinya Roca Sorra Taronja Vela Xaloc".split()


def write(name, longest, title, text, url=None):
    if len(text) > longest:
        text = text[:longest].rsplit("\n", 1)[0]
    (OUT / f"{name}.txt").write_text((f'<fetched_page url="{url}" title="{title}">\n{text}\n</fetched_page>' if url else f"{title}\n\n{text}") + "\n")


def table(name, longest, title, before, head, make, url=None):
    r = random.Random(name)
    write(name, longest, title, f"{before}\n\n{' | '.join(head)}\n" + "\n".join(" | ".join(str(c) for c in make(r, i)) for i in range(220)), url)


OUT.mkdir(exist_ok=True)
MONTHS = "Jan Feb Mar Apr May Jun Jul Aug Sep Oct Nov Dec".split()
garden = "https://www.hortdelriu.example"
table("sowing", 6000, "What to sow and when", "By month, for gardens under 400 metres.", ["Plant", "Sow from", "To", "Where", "Depth cm", "Apart cm", "Pick after weeks", "Stands frost"], lambda r, i: [
    f"{r.choice(['Carrot', 'Onion', 'Pea', 'Lettuce', 'Leek', 'Radish', 'Spinach', 'Chard', 'Cabbage', 'Turnip', 'Garlic', 'Broad bean'])} {r.choice(WORDS)}", r.choice(MONTHS), r.choice(MONTHS), r.choice(["open ground", "pot", "under glass"]),
    r.randrange(1, 6), r.randrange(3, 60), r.randrange(4, 34), r.choice(["yes", "no", "light"])], f"{garden}/calendari")
table("seeds", 4500, "Broad beans", "A packet does about five metres.", ["Name", "Sow", "Height cm", "Pods cm", "Early", "Packet g", "Euros"], lambda r, i: ["Aguadulce", "autumn", 110, 25, "yes", 100, "3.20"] if i == 0 else [
    f"{r.choice(WORDS)} {r.randrange(2, 90)}", r.choice(["autumn", "spring", "both"]), r.randrange(60, 150), r.randrange(10, 32), r.choice(["yes", "no"]), r.choice([50, 100, 250]), f"{r.randrange(2, 7)}.{r.choice(['40', '60', '90'])}"], f"{garden}/llavors/faves")
rules = ["The plot is worked by its holder.", "Fires need a permit of the town hall and are allowed from 15 October to 15 March, ten metres from any tree, with water at hand. A neighbour may object.", "Water is taken in the turns that the paper of each plot names.", "Dogs are on a lead.", "Poisons are not used.",
         "The key is lent against a deposit.", "What is built needs the consent of the environment office.", "Paths are kept free to a width of one metre.", "A plot left alone for six months goes to the next on the list."]
table("rules", 5500, "RULES OF THE TOWN'S ALLOTMENTS", "\n".join(f"{i + 1}. {x}" for i, x in enumerate(rules)) + "\n\nThe plots", ["Plot", "Square metres", "Tap", "Shade", "Since", "Path"], lambda r, i: [i + 1, r.choice([40, 50, 60, 80]), f"T{r.randrange(1, 19)}", r.choice(["none", "morning", "evening"]), r.randrange(2009, 2027), r.choice("ABCDE")])
table("tomatoes", 6500, "Tomatoes", "Days are counted from planting out.", ["Name", "Kind", "For", "Days", "Height cm", "Illnesses", "Care", "Packet"], lambda r, i: [
    f"{r.choice(WORDS)} {r.choice(['Red', 'Rose', 'Black', 'Gold'])} {r.randrange(1, 60)}", r.choice(["cherry", "round", "ribbed", "pear", "for hanging"]), r.choice(["salad", "sauce", "bread", "drying"]), r.randrange(55, 98), r.randrange(60, 230), r.choice(["stands most", "splits", "takes blight"]), r.choice(["easy", "some", "much"]), f"{r.randrange(2, 5)}.{r.choice(['20', '50', '80'])}"], f"{garden}/llavors/tomaquets")
table("tools", 6000, "Keeping tools", "Rust comes off with vinegar and a brush. Oil keeps it off.", ["Tool", "Clean with", "Oil", "Angle of the edge", "File", "Every"], lambda r, i: [
    f"{r.choice(['Hoe', 'Spade', 'Rake', 'Shears', 'Sickle', 'Trowel', 'Fork', 'Saw'])} {r.choice(WORDS)}", r.choice(["vinegar", "wire brush", "steel wool", "sand"]), r.choice(["linseed", "camellia", "none"]), f"{r.randrange(15, 50)} degrees", r.choice(["flat", "round", "stone"]), r.choice(["month", "season", "use"])], "https://www.eines.example/manteniment")

table("lift", 6000, "TWO OFFERS FOR THE DOOR MOTOR OF THE LIFT", "A. Elevadors Roura. Door motor and its control, fitted: 4,860.00 without VAT. Holds sixty days.\nB. Ascensors Vila. Door motor, fitted: 3,950.00 with VAT. Holds only together with a contract of maintenance for five years at 98 euros a month.\n\nParts in both", ["Part", "Number", "Pieces", "Weight kg", "Hours", "Life in years"], lambda r, i: [
    f"{r.choice(['Belt', 'Roller', 'Sensor', 'Bracket', 'Board', 'Cable', 'Limit switch', 'Shoe'])} {r.choice(WORDS)}", f"{r.randrange(100, 999)}-{r.randrange(1000, 9999)}", r.randrange(1, 9), f"{r.uniform(.1, 9):.1f}", f"{r.uniform(.1, 2):.1f}", r.randrange(5, 20)])
law = ["The call names the day, the hour and the place of the first and the second call, and the points to be voted.", "It lists the owners who owe payments.", "An owner who owes payments when the meeting begins may speak and does not vote.", "The minutes are closed by the president and the secretary within ten days.", "What needs three fifths is counted by owners and by shares."]
table("law", 5000, "Meetings of owners", "\n".join(f"{i + 1}. {x}" for i, x in enumerate(law)) + "\n\nWhat each matter needs", ["Matter", "Majority", "Absent count", "Second call", "Article"], lambda r, i: [
    f"{r.choice(['Lift', 'Ramp', 'Antenna', 'Paint', 'Garden', 'Pool', 'Boiler', 'Door', 'Awning', 'Chargers'])}, {r.choice(['new', 'repair', 'change', 'removal'])}", r.choice(["simple", "three fifths", "all", "one third"]), r.choice(["yes", "no"]), r.choice(["yes", "no"]), f"17.{r.randrange(1, 13)}"], "https://www.comunitats.example/llei/juntes")
table("cleaning", 4500, "Cleaning of stairs", "Euros a month with products, VAT apart.", ["Company", "Floors", "Flats", "Days a week", "Glass", "Euros"], lambda r, i: [f"{r.choice(WORDS)} Net", r.randrange(3, 8), r.randrange(6, 30), r.choice([1, 2, 3]), r.choice(["monthly", "no"]), r.randrange(180, 520, 5)], "https://www.netejes.example/comunitats/preus")
table("bylaws", 4500, "BYLAWS OF THE BUILDING", "1. The costs are shared by the coefficients below.\n2. The premises on the ground floor do not take part in the costs of the lift nor of the stairs.\n3. The presidency goes by turns, a year each.\n4. Animals are allowed.\n5. Nothing stands on the stairs.\n\nCoefficients and works since 1978", ["Year", "Work", "Euros", "Share of a flat", "Paid"], lambda r, i: [
    1978 + i % 48, r.choice(["paint", "pipes", "facade", "cellar", "letter boxes", "antenna", "door"]), r.randrange(100, 9000), f"{r.uniform(5, 8):.2f} %", r.choice(["yes", "in parts"])])
table("intercoms", 6500, "Intercoms", "Prices for a panel and one telephone.", ["Model", "Wires", "Picture", "Rings a mobile", "Homes up to", "Panel mm", "Euros"], lambda r, i: [
    f"{r.choice(WORDS)} {r.randrange(100, 990)}", r.choice([2, 4, 5]), r.choice(["none", "black and white", "colour"]), r.choice(["yes", "no"]), r.choice([8, 16, 32, 64]), f"{r.randrange(90, 180)} x {r.randrange(180, 330)}", r.randrange(60, 520)], "https://www.porters.example/sistemes")
table("closers", 6000, "Door closers", "The strength goes by the width and the weight of the door.", ["Model", "Strength", "Door mm", "Door kg", "End speed can be set", "Holds open", "Colour", "Euros"], lambda r, i: [
    f"{r.choice(WORDS)} {r.randrange(10, 99)}", (s := r.randrange(2, 7)), 700 + s * 75, 10 + s * 13, r.choice(["yes", "no"]), r.choice(["yes", "no"]), r.choice(["silver", "white", "brown"]), r.randrange(29, 190)], "https://www.ferreteria.example/tancaportes")

table("plan", 5500, "Plans for the half marathon", "Easy is a pace at which you can talk. Each fourth week is lighter.", ["Plan", "Week", "First run km", "Second run km", "Long run km", "Extra"], lambda r, i: [
    ["Beginner", "Middle", "Fast"][i // 16 % 3], i % 16 + 1, r.randrange(4, 8), r.randrange(4, 10), min(19, 7 + i % 16) if i % 4 != 3 else 8, r.choice(["none", "hills", "strides", "bicycle", "core"])], "https://www.correm.example/plans/mitja")
table("shoes", 5000, "Running shoes", "Drop is the difference between heel and toe.", ["Shoe", "Kind", "Drop mm", "Weight g", "Foam", "For km", "Euros"], lambda r, i: ["Brisa 4", "neutral", 8, 262, "soft", 800, 129] if i == 0 else [
    f"{r.choice(WORDS)} {r.randrange(1, 12)}", r.choice(["neutral", "support", "trail", "race"]), r.randrange(0, 13), r.randrange(190, 340), r.choice(["soft", "firm", "plate"]), r.randrange(300, 1000, 50), r.randrange(60, 260)], "https://www.sabates.example/running")
table("gels", 4500, "Gels", "One each forty minutes, with water.", ["Gel", "Taste", "Sugar g", "Salt mg", "Caffeine mg", "Thickness", "Euros"], lambda r, i: [
    f"{r.choice(WORDS)} Go {r.randrange(1, 50)}", r.choice(["lemon", "cola", "berry", "coffee", "neutral", "salted caramel"]), r.randrange(18, 45), r.randrange(10, 250), r.choice([0, 0, 30, 75, 100]), r.choice(["thin", "thick", "jelly"]), f"{r.uniform(1, 3.6):.2f}"], "https://www.correm.example/gels")
table("stretching", 6500, "Stretching", "Warm, slowly, and never into pain.", ["Exercise", "Part", "Seconds", "Times", "Standing", "Level"], lambda r, i: [
    f"{r.choice(['Wall', 'Step', 'Floor', 'Towel', 'Chair', 'Lunge', 'Bridge', 'Figure four'])} {r.choice(WORDS)}", r.choice(["calf", "front of the thigh", "back of the thigh", "hip", "back", "foot"]), r.randrange(15, 60, 5), r.randrange(1, 5), r.choice(["yes", "no"]), r.choice(["all", "used to it"])], "https://www.correm.example/estiraments")
table("hotels", 6500, "Where to sleep in Vilafort", "Prices for one night in February, two people.", ["House", "Stars", "From the start m", "First coffee", "Lift", "Parking", "Can be cancelled", "Euros"], lambda r, i: [
    f"{r.choice(['Hostal', 'Hotel', 'Fonda', 'Ca'])} {r.choice(WORDS)} {r.choice(['Vell', 'Nou', 'Mar', 'Pla'])}", r.randrange(1, 5), r.randrange(100, 4200, 50), r.choice(["6:30", "7:00", "7:30", "8:30"]), r.choice(["yes", "no"]), r.choice(["free", "no", "9 euros"]), r.choice(["yes", "until the day before", "no"]), r.randrange(44, 170)], "https://www.vilafort.example/dormir")

table("parish", 6000, "Books of the parishes", "Films can be read in the hall without paying, after signing up as a reader.", ["Parish", "Book", "Kind", "From", "To", "Film", "State"], lambda r, i: ["Sant Aniol", 14, "baptisms", 1884, 1897, "F-2213", "good"] if i == 0 else [
    f"Sant {r.choice(['Aniol', 'Julià', 'Pere', 'Esteve', 'Feliu', 'Martí'])} de {r.choice(WORDS)}", r.randrange(1, 40), r.choice(["baptisms", "marriages", "burials"]), (a := r.randrange(1610, 1930)), a + r.randrange(5, 30), f"F-{r.randrange(1000, 9999)}", r.choice(["good", "damp", "pages missing"])], "https://www.arxiudiocesa.example/llibres")
table("ships", 5000, "Sailings from Barcelona, 1913", "Lists of passengers are given where they are kept.", ["Ship", "Line", "Day", "To", "Calls at", "Passengers", "List"], lambda r, i: [
    f"{r.choice(['Reina', 'Conde', 'Ciudad de', 'Santa', 'Duque de', 'Isla de'])} {r.choice(WORDS)}", r.choice(["Transatlantica", "Pinillos", "Lloyd", "Italiana"]), f"{r.randrange(1, 29)} {r.choice(MONTHS)}", r.choice(["Buenos Aires", "Havana", "Montevideo", "Veracruz"]), r.choice(["Cadiz", "Malaga", "Las Palmas"]), r.randrange(200, 1600), r.choice(["kept", "lost", "in part"])], "https://www.vaixells.example/barcelona/1913")
r = random.Random("letter")
lines = ["The wheat came in dry this year and the men were paid on the day.", "Last winter's flu took many here, the baker among them.", "I send forty pesos with this, and the rest when the owner pays.", "The river stood in the lower streets for a week.", "Tell mother that the hand is better and that I can hold the pen again.", "There are many of ours here, and on Sundays we sing.", "Of the price of maize I will not speak, it makes me angry.", "A man from Olot has opened a shop with oil from home."]
write("letter", 4500, "LETTER, four sheets, in ink. What could be read of it.", "Rosario, 2 February 1919\n\nDear parents,\n\n" + "\n".join(f"[{i + 1}] {r.choice(lines)} {r.choice(lines)}" for i in range(24)) + "\n[25] The watch is for Quimeta when she is grown, keep it for her.\n[26] Your son who does not forget you, Isidre")
table("printers", 4000, "Books in small numbers", "Prices for one copy, of five.", ["Book", "Pages", "Cover", "Paper g", "Size cm", "Days", "Euros"], lambda r, i: [f"{r.choice(WORDS)} {r.randrange(10, 99)}", r.choice([32, 40, 48, 64]), r.choice(["hard", "soft", "linen"]), r.choice([90, 120, 150, 170]), r.choice(["15 x 21", "21 x 21", "21 x 30"]), r.randrange(4, 18), f"{r.randrange(12, 40)}.{r.choice(['00', '50', '90'])}"], "https://www.llibresapetici.example/preus")
table("abbreviations", 6500, "Abbreviations in old hands", "A stroke over a word says that letters are missing.", ["Written", "Read", "Century", "In", "Sign"], lambda r, i: [
    f"{r.choice(['dn', 'nr', 'ff', 'sr', 'ma', 'pr', 'jo', 'qd', 'vn', 'xr'])}{r.choice(['a', 'o', 's', 't', 'm'])}{r.choice(['~', '.', '°', ''])}", r.choice(["Dominus", "noster", "fratres", "senyor", "Maria", "presbyter", "Joan", "quod", "vulgo", "Christus"]), r.choice(["16th", "17th", "18th", "19th"]), r.choice(["Latin", "Catalan", "Castilian"]), r.choice(["stroke", "loop", "point", "small letter above"])], "https://www.paleografia.example/abreviatures")
table("photos", 6000, "Keeping photographs", "Dry, dark, cool, and upright.", ["Kind", "Years", "Harm", "Sleeve", "Humidity %", "Lies"], lambda r, i: [
    f"{r.choice(['Albumen', 'Silver', 'Glass plate', 'Postcard', 'Cabinet card', 'Colour print', 'Slide'])} {r.choice(WORDS)}", (a := r.randrange(1860, 1980)), r.choice(["fades", "yellows", "cracks", "sticks", "mirrors"]), r.choice(["paper", "polyester", "card"]), r.randrange(28, 50), r.choice(["upright", "flat"])], "https://www.conservacio.example/fotografies")

bees = "https://www.apicultura.example"
table("feeding", 5500, "Feeding bees", "Syrup two to one in early autumn. Fondant from the first frosts.", ["Food", "Sugar %", "Kilos", "Below degrees", "Eaten in days", "Euros a kilo"], lambda r, i: [
    f"{r.choice(['Syrup', 'Fondant', 'Candy', 'Pollen cake'])} {r.choice(WORDS)}", r.randrange(50, 99), r.choice([1, 2.5, 5, 14]), r.randrange(-5, 18), r.randrange(3, 40), f"{r.uniform(1, 7):.2f}"], f"{bees}/alimentacio")
table("mites", 5500, "Varroa", "More than ten a day in autumn want treating at once. Strips are taken out again after the weeks that their paper names.", ["Remedy", "What", "Weeks", "Not below degrees", "Brood", "Works %"], lambda r, i: [
    f"{r.choice(WORDS)} {r.randrange(1, 60)}", r.choice(["strips", "acid, trickled", "acid, smoke", "thymol"]), r.randrange(1, 9), r.randrange(2, 16), r.choice(["none", "any"]), r.randrange(60, 99)], f"{bees}/varroa")
table("distances", 4500, "How far hives stand from other things", "In metres.", ["From", "Up to 10 hives", "More", "With a hedge", "Article"], lambda r, i: [["a path", 25, 50, 15, 4], ["a stable", 100, 200, 60, 4]][i] if i < 2 else [
    f"{r.choice(['a road', 'a house', 'a school', 'another apiary', 'a well', 'a camp'])}, {r.choice(WORDS)}", r.randrange(25, 400, 25), r.randrange(50, 800, 50), r.randrange(10, 200, 5), r.randrange(3, 12)], "https://www.agricultura.example/apiaris/distancies")
table("flowers", 6500, "Flowers for bees", "Nectar and pollen from 0 to 5.", ["Plant", "Blooms from", "To", "Nectar", "Pollen", "Height cm", "Sun", "Water"], lambda r, i: [
    f"{r.choice(['Rosemary', 'Thyme', 'Lavender', 'Ivy', 'Borage', 'Heather', 'Sage', 'Clover', 'Savory'])} {r.choice(WORDS)}", r.choice(MONTHS), r.choice(MONTHS), r.randrange(0, 6), r.randrange(0, 6), r.randrange(10, 220), r.choice(["full", "half", "shade"]), r.choice(["little", "some", "much"])], f"{bees}/flors")
table("candles", 6000, "Candles of wax", "Wax melts at 62 to 64 degrees. Warm it over water.", ["Candle", "Wide mm", "High mm", "Wick", "Wax g", "Burns h", "Mould"], lambda r, i: [
    f"{r.choice(WORDS)} {r.randrange(1, 90)}", (w := r.randrange(12, 90)), r.randrange(40, 260), f"3 x {max(6, w // 3)}", r.randrange(20, 900), r.randrange(2, 110), r.choice(["silicone", "metal", "none, dipped"])], "https://www.espelmes.example/cera")
print("\n".join(f"{p.stat().st_size:6} {p.name}" for p in sorted(OUT.glob("*.txt"))))

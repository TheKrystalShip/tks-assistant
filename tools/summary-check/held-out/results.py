"""Writes the long results of the set, the same bytes on every run: python3 -I results.py"""
import datetime
import pathlib
import random

OUT = pathlib.Path(__file__).resolve().parent / "results"
OUT.mkdir(exist_ok=True)


def save(name, lines, url=None, title=None):
    text = "\n".join(lines) + "\n"
    if url:
        text = f'<fetched_page url="{url}" title="{title}">\n{text}</fetched_page>\n'
    (OUT / f"{name}.txt").write_text(text, encoding="utf-8")


def size(lines):
    return sum(len(line) + 1 for line in lines)


def fill(rng, head, fixed, row, until, tail=()):
    """The head, rows until the text is long enough with the fixed ones among them, and the tail."""
    rows, seen = list(fixed), set(fixed)
    while size(head) + size(rows) + size(tail) < until:
        line = row(rng)
        if line not in seen:
            seen.add(line)
            rows.append(line)
    rng.shuffle(rows)
    return [*head, *rows, *tail]


# n01, the old dinghy

def ply():
    rng = random.Random(101)

    def row(r):
        wood, standard, base = r.choice([
            ("okoume", "BS 1088", 9.5), ("sapele", "BS 1088", 12.5), ("larch", "exterior", 5.5),
            ("birch", "exterior", 7.0), ("pine", "exterior", 4.8), ("meranti", "BS 6566", 7.8)])
        mm = r.choice([4, 6, 9, 12, 15, 18])
        big = r.choice([True, True, False])
        price = round(base * (mm + 1.5) * (1 if big else 0.55) * r.uniform(0.95, 1.1))
        if wood == "sapele" and mm == 6 and big:
            mm = 9
            price += 32
        return (f"{wood} | {mm} mm | {'2440 x 1220' if big else '1220 x 1220'} | {standard} | {r.choice([3, 5, 7])} | "
                f"{mm * (1.7 if big else 0.85):.1f} | {price} | {r.choice(['in the yard', 'two days', 'to order'])}")

    save("ply", fill(rng, [
        "Plywood for boats and for outdoors",
        "Prices in euros with VAT, collected from the yard. We cut to size for 3 euros a cut.",
        "",
        "Boards marked BS 1088 are glued for boiling water and have no gaps in the inner layers. Boards sold as exterior "
        "have the same glue, but gaps and knots inside are allowed, and water gathers there. BS 6566 stands between the two.",
        "",
        "Wood | Thickness | Size mm | Standard | Layers | kg | Price | When",
    ], ["sapele | 6 mm | 2440 x 1220 | BS 1088 | 5 | 10.2 | 94 | in the yard",
        "okoume | 6 mm | 2440 x 1220 | BS 1088 | 5 | 8.1 | 71 | two days"], row, 5400),
        "https://www.lagantimber.example/marine-ply", "Plywood for boats")


def paint():
    rng = random.Random(102)

    def row(r):
        maker = r.choice(["Skerries", "Halyard", "Oxbow", "Dunlin", "Copeland"])
        kind = r.choice(["enamel, one-part", "enamel, two-part", "undercoat, one-part", "primer, two-part",
                         "varnish, one-part", "varnish, two-part"])
        colour = "clear" if kind.startswith("varnish") else r.choice(
            ["signal yellow", "dark green", "navy blue", "cream", "ivory", "red lead", "light grey", "black"])
        ml = r.choice([375, 750, 750, 2500])
        price = round(ml / 750 * r.uniform(21, 34) * (1.5 if "two" in kind else 1), 2)
        return (f"{maker} | {kind} | {colour} | {ml} | 12 | {r.choice([2, 3, 3])} | "
                f"{r.choice([8, 12, 16, 24])} | {price:.2f}")

    save("paint", fill(rng, [
        "Paint and varnish for small boats",
        "Coverage in square metres for one litre and one coat. Hours are between coats at 15 degrees.",
        "",
        "One-part paints dry in the air and are put on with a brush or a foam roller. Two-part paints are harder and keep "
        "their shine for longer. Their hardener holds isocyanates: they ask for a mask fed with air, and nobody with an "
        "allergy to resins should work with them. Never put a two-part paint over an old one-part one.",
        "",
        "Maker | Kind | Colour | ml | m2 a litre | Coats | Hours | Price",
    ], ["Skerries | enamel, one-part | signal yellow | 750 | 12 | 3 | 16 | 24.50",
        "Skerries | enamel, one-part | dark green | 750 | 12 | 2 | 16 | 24.50"], row, 5300),
        "https://www.skerrieschandlery.example/paint", "Paint and varnish")


def trailer():
    rng = random.Random(103)

    def row(r):
        axle = r.choice([350, 500, 750, 750, 1000, 1300])
        return (f"{r.choice(['Rathmore', 'Ballin', 'Indespan', 'Knott-Lee', 'Avondale'])} | {axle} | {'yes' if axle > 750 else 'no'} | "
                f"{r.choice(['145 R10', '155 R13', '4.00-8', '4.80-8', '165 R13'])} | {r.choice([4, 5])} x {r.choice([100, 112, 115])} | "
                f"{r.choice([45, 50, 55, 60, 65])} psi | {r.choice([34, 40, 47, 60])} mm | {r.randint(1968, 2024)}")

    save("trailer", fill(rng, [
        "Towing a small trailer",
        "For trailers up to 750 kg fully loaded, behind a private car.",
        "",
        "- No brakes, no test and no registration of its own are needed up to 750 kg.",
        "- At the back it carries the number plate of the car, lit, and two red lights, two brake lights, two indicators "
        "and two red triangles that reflect.",
        "- It has mudguards, and a chain or a cable that holds it if the coupling opens.",
        "- The tyres have at least 1.6 mm of tread and no cracks that show the cords. The age of the trailer does not matter.",
        "- With an ordinary licence the car and the trailer together may weigh 3,500 kg.",
        "- The limit is 80 km an hour on every road.",
        "",
        "Axles and their wheels, by maker and year of the plate",
        "Maker | Load kg | Brakes | Tyre | Studs | Pressure | Bearing | From",
    ], ["Rathmore | 500 | no | 4.00-8 | 4 x 100 | 50 psi | 34 mm | 1974"], row, 5300),
        "https://www.roadpages.example/trailers/light", "Towing a small trailer")


def rigging():
    rng = random.Random(104)
    head = [
        "Setting up a GP14",
        "By wind and by who is on board. Lengths in millimetres, tension in the units of the usual gauge.",
        "",
        "1. Step the mast and pin it. Hoist the jib before the shrouds are made tight.",
        "2. The rake is the length of a tape hoisted on the main halyard, from the top to the middle of the transom.",
        "3. In light wind let everything out a little: a full sail pulls sooner. As it blows more, flatten the sails with the "
        "outhaul, then the kicker, then the cunningham.",
        "4. When the helm pulls hard, raise the centreboard a quarter before you let the main go.",
        "5. Reef on land. With a young crew reef from force 4 on.",
        "",
        "Knots | Crew kg | Rake | Shrouds | Jib lead | Outhaul | Kicker | Board",
    ]
    rows = []
    for knots in ["0-4", "4-7", "7-10", "10-13", "13-16", "16-19", "19-22", "22-25"]:
        step = int(knots.split("-")[0])
        for kg in range(90, 180, 8):
            rows.append(f"{knots} | {kg} | {6620 - step * 5 + rng.randint(-6, 6)} | {18 + step // 2 + rng.randint(0, 3)} | "
                        f"{'forward' if step < 7 else 'middle' if step < 16 else 'aft'} {rng.randint(0, 40)} | "
                        f"{'loose' if step < 7 else 'firm' if step < 13 else 'hard'} | "
                        f"{'none' if step < 4 else 'light' if step < 10 else 'firm' if step < 19 else 'hard'} | "
                        f"{'down' if step < 16 else 'three quarters'}")
    save("rigging", [*head, *rows], "https://www.gp14pages.example/tuning", "Setting up a GP14")


def lakewind():
    rng = random.Random(105)
    rows = []
    for year in (2023, 2024, 2025):
        for day in range(1, 31):
            if year == 2023 and day % 2:
                continue
            morning = rng.randint(2, 9)
            noon = morning + rng.randint(1, 5)
            late = noon + rng.randint(1, 6)
            rows.append(f"{day:02d}/06/{year} | {morning} kn {rng.choice(['W', 'SW', 'S', 'NW'])} | "
                        f"{noon} kn {rng.choice(['W', 'SW', 'S', 'NW'])} | {late} kn {rng.choice(['W', 'SW', 'SW', 'NW'])} | "
                        f"{late + rng.randint(2, 9)} | {noon - rng.randint(0, 5)} kn {rng.choice(['W', 'SW', 'S', 'NW'])} | "
                        f"{rng.randint(13, 18)} | {rng.randint(13, 24)} | {rng.choice(['dry', 'dry', 'showers', 'rain', 'sun', 'cloud'])}")
    save("lakewind", [
        "Lough Derra, wind at the slip in June",
        "Read by the club's mast, in knots, with the strongest gust of the day. Water and air in degrees.",
        "",
        "The wind on the lake is mostly made by the sun: light until ten, strongest between two and five, gone by eight. "
        "The north shore lies under the trees and has the least of it. The red flag goes up at 18 knots on the mast.",
        "",
        "Day | 9:00 | 12:00 | 15:00 | Gust | 18:00 | Water | Air | Sky",
        *rows,
    ], "https://www.derralake.example/weather/june", "Wind on the lake")


# n02, a new hip

def leaflet():
    rng = random.Random(201)
    names = ["ankle up and down", "tighten the thigh", "bend the knee lying down", "leg to the side, lying", "stretch the knee, sitting",
             "stand up from a high chair", "walk with two crutches", "steps, good leg first going up", "stand on both feet, let go"]
    rows = []
    for day in range(0, 18):
        for name in rng.sample(names, 6):
            rows.append(f"{day} | {name} | {rng.choice([5, 8, 10, 12, 15])} | {rng.choice([2, 3, 4, 5])} | {rng.choice(['bed', 'chair', 'standing'])}")
    save("leaflet", [
        "A new hip: leaflet for patients and those at home",
        "Orthopaedics, ward C2. Keep this leaflet until the last check-up.",
        "",
        "- You go home after one or two nights, when you can walk to the toilet and climb a flight of stairs with crutches.",
        "- For six weeks: do not bend the hip further than a right angle, do not cross your legs, do not turn on the new leg.",
        "- For six weeks: sleep on your back, with a pillow between the knees.",
        "- The seat of a chair, the bed and the toilet are at least 50 cm high.",
        "- For six weeks: no driving and no cycling. A stationary bicycle from week four.",
        "- White stockings day and evening for six weeks; off at night, on again before you get up.",
        "- Take loose rugs away and put a light between the bed and the toilet.",
        "- Ring the ward, day and night, for: fever above 38.5, a wound that leaks after day five, a calf that is thick and "
        "painful, sudden pain with a leg that looks shorter, or if you are confused or see things that are not there.",
        "",
        "The first weeks, day by day",
        "Day | Exercise | Times | A day | Where",
        *rows,
    ])


def loan():
    rng = random.Random(202)

    def row(r):
        thing = r.choice(["wheelchair", "walker with four wheels", "walking frame", "shower stool", "bath board", "bed table",
                          "commode chair", "sliding sheet", "ramp", "transfer board", "bed rail", "bed pan", "standing chair", "stocking frame",
                          "leg rest", "cushion against sores", "hospital bed", "perching stool", "rail for the toilet"])
        kind = r.choice(["loan", "loan", "rent", "sale"])
        price = {"loan": "0", "rent": f"{r.uniform(2, 24):.2f} a week", "sale": f"{r.uniform(8, 120):.2f}"}[kind]
        return (f"{thing} | {r.choice(['S', 'M', 'L', 'one size'])} | up to {r.choice([100, 120, 130, 150, 160])} kg | {kind} | {price} | "
                f"{r.choice(['Zutphen', 'Deventer', 'Apeldoorn'])} | {r.randint(0, 14)}")

    save("loan", fill(rng, [
        "Loan shop for care at home",
        "Loan is free for 26 weeks with the basic insurance. Bring an identity card and the number of the insurance.",
        "",
        "After 26 weeks ask for a longer loan through the insurance, or bring the things back clean. A thing that comes back "
        "late costs 5 euros a week. What is for rent or for sale is not paid by the basic insurance.",
        "",
        "Thing | Size | Carries | How | Price | Shop | In stock",
    ], ["bed blocks, 4 pieces, 10 cm | one size | up to 250 kg | loan | 0 | Zutphen | 6",
        "raised toilet seat, 10 cm | one size | up to 150 kg | loan | 0 | Zutphen | 9",
        "elbow crutches, a pair | one size | up to 130 kg | loan | 0 | Zutphen | 22",
        "grabber, 80 cm | one size | - | sale | 14.95 | Zutphen | 11"], row, 5700),
        "https://www.uitleenzorg.example/assortiment", "Loan shop for care at home")


def meds():
    rng = random.Random(203)
    groups = [
        ("anti-inflammatory", ["ibuprofen", "naproxen", "diclofenac", "meloxicam", "etoricoxib"], "3 days"),
        ("herbs and oils", ["ginkgo", "garlic capsules", "fish oil", "ginseng", "St John's wort", "turmeric capsules"], "7 days"),
        ("blood pressure", ["losartan", "lisinopril", "perindopril", "valsartan"], "the morning itself"),
        ("sugar", ["metformin", "gliclazide", "dapagliflozin", "empagliflozin"], "1 day"),
        ("blood thinner", ["apixaban", "rivaroxaban", "dabigatran", "edoxaban"], "2 days"),
        ("cholesterol", ["simvastatin", "atorvastatin", "rosuvastatin"], "go on"),
        ("heart", ["metoprolol", "bisoprolol", "atenolol", "sotalol"], "go on"),
        ("stomach", ["omeprazole", "pantoprazole", "esomeprazole"], "go on"),
        ("thyroid", ["levothyroxine", "liothyronine"], "go on"),
        ("bladder", ["tamsulosin", "alfuzosin", "solifenacin", "mirabegron"], "go on"),
        ("water tablet", ["furosemide", "hydrochlorothiazide", "bumetanide", "chlortalidone"], "the morning itself"),
        ("sleep and nerves", ["temazepam", "oxazepam", "lorazepam", "mirtazapine", "sertraline", "citalopram"], "ask the ward"),
    ]
    rows = [f"{name} | {group} | {stop} | {rng.choice(['same evening', 'next morning', 'day 3', 'after the last injection'])} | "
            f"{rng.choice(['doctor', 'pharmacist', 'ward'])} | {rng.choice(['tablets', 'capsules', 'tablets, coated', 'drops'])}"
            for group, names, stop in groups for name in names]
    rng.shuffle(rows)
    save("meds", [
        "Medicines around the operation: Mr. W. Hoekstra, born 1947",
        "Printed by the hospital's pharmacy. His own list, as he gave it: losartan 50 mg, simvastatin 20 mg, tamsulosin 0.4 mg.",
        "",
        "After the operation",
        "- paracetamol 1,000 mg, four times a day",
        "- oxycodone 5 mg, at most four times a day, only when the paracetamol is not enough, at most seven days",
        "- macrogol, one sachet a day as long as he takes oxycodone",
        "- nadroparin 0.3 ml, one injection under the skin every evening, 28 days from the day of the operation",
        "- the simvastatin goes on, the losartan again from the next morning",
        "",
        "The injection, step by step",
        "1. Wash your hands. Let the syringe lie in the room for half an hour first: cold stings.",
        "2. Sit or lie down. Choose a place on the belly, three fingers away from the navel, left one evening and right the next.",
        "3. Do not push the air bubble out. Take a fold of skin between two fingers and hold it until the needle is out again.",
        "4. Straight in, slowly down to the end, count to ten, out. Do not rub.",
        "5. The syringe goes into the yellow box, and the box goes back to the pharmacy when it is full.",
        "A blue spot is nothing to worry about. Ring if it grows larger than a hand, or if the gums or the nose bleed for more than a quarter of an hour. "
        "Forgotten in the evening: take it the next morning, never two together.",
        "",
        "Tell us about everything he takes, also what was bought without a prescription. How long before the operation a "
        "medicine is stopped, and when it is taken again:",
        "",
        "Medicine | Kind | Stop before | Again from | Ask | Packs seen as",
        *rows,
        "",
        "Side effects are told to the ward and written in his file, so that nobody gives him the same again.",
    ])


def bus():
    rng = random.Random(204)
    stops = ["Leeuweriklaan", "Coehoornsingel", "Station", "Houtmarkt", "Laarstraat", "Warnsveldseweg", "Den Elterweg", "Buurthuis De Vink"]
    rows = []
    for days, first, last in (("weekdays", 7, 21), ("Sat", 8, 18), ("Sun", 10, 17)):
        for hour in range(first, last + 1):
            for start in ((7, 37)):
                times, minute = [], hour * 60 + start
                for _ in stops:
                    if minute % 60 in (10, 30):
                        minute += 1
                    times.append(f"{minute // 60:02d}:{minute % 60:02d}")
                    minute += rng.choice([2, 3, 3, 4, 5])
                rows.append(f"{days} | " + " | ".join(times) + f" | {rng.choice(['low floor', 'low floor', 'low floor', 'step 28 cm'])}")
    save("bus", [
        "Line 3, from the Leeuweriklaan to the Buurthuis De Vink",
        "Valid until the middle of December. On public holidays as on Sundays.",
        "",
        "A bus with a low floor kneels at the stop on request: press the blue button by the door. The seats with a red cushion "
        "are for people who cannot stand well; they are 47 cm high. Buses with a step have a rail on both sides. Hold your card "
        "to the reader when you get on and when you get off. Someone who comes along to help rides free with a companion card.",
        "",
        "Days | " + " | ".join(stops) + " | Bus",
        *rows,
    ], "https://www.stadsbusijssel.example/lijn-3", "Line 3")


def exercises():
    rng = random.Random(205)
    names = [
        "sit down and stand up without hands", "leg backwards, standing", "leg to the side, standing", "small squats at the kitchen counter",
        "up on the toes", "step up on 10 cm, good leg", "step up on 10 cm, new leg", "walk along the counter, no crutch", "stand on the new leg",
        "bridge, lying on the back", "stationary bicycle", "walk outside", "stairs, foot over foot", "heel to toe along a line"]
    rows = []
    for week in range(3, 13):
        for name in rng.sample(names, 11):
            minutes = name in ("stationary bicycle", "walk outside")
            amount = f"{rng.choice([4, 6, 8]) + week} min" if minutes else f"{rng.choice([6, 8, 10])} times"
            rows.append(f"{week} | {name} | {amount} | {rng.choice([2, 3])} | {rng.choice(['two crutches', 'one crutch', 'a hand on the wall']) if week < 7 else 'free'}"
                        f" | {rng.randint(2, 4)}")
    save("exercises", [
        "Exercises at home, week 3 to week 12",
        "Pain up to 4 out of 10 while you do them is allowed. If it is still there the next morning, do half.",
        "",
        "Two crutches until you walk without a limp, then one, on the side of the good leg. Shoes on, never socks alone. "
        "Every exercise slowly: two counts up, three counts down. Drink something afterwards.",
        "",
        "Week | Exercise | How much | Rounds | Support | Pain at most",
        *rows,
    ])


# n03, the choir's concert

def repertoire():
    rng = random.Random(301)
    fixed = [
        ("Cantique de Jean Racine", "Fauré", 5.5, "ready", "French"), ("For the Beauty of the Earth", "Rutter", 3.5, "ready", "English"),
        ("A Gaelic Blessing", "Rutter", 2.0, "ready", "English"), ("The Lark on Skirrid Hill", "M. Ellery", 6.0, "new", "English")]
    first = ["Song of", "Evening at", "The Road to", "Carol of", "Farewell to", "Morning on", "The Bells of", "Lullaby for", "Winter in", "The Girl from"]
    last = ["Merrow", "the Usk", "Tal-y-Coed", "the Sugar Loaf", "Saint Teilo", "the Drovers", "Pandy", "the Weir", "Llanthony", "the Ferry", "the Miller"]
    who = ["trad.", "arr. H. Vaughan", "O. Pryce-Lewis", "Mendelssohn", "Brahms", "arr. G. Tudor", "Stanford", "Holst", "J. Maddocks"]
    pieces = [(f"{a} {b}", rng.choice(who), rng.choice([2.0, 2.5, 3.0, 3.5, 4.0, 4.5, 5.0]), rng.choice(["ready", "ready", "rusty", "half learnt", "new"]),
               rng.choice(["English", "Welsh", "Welsh", "Latin", "German"])) for a in first for b in rng.sample(last, 7)]
    rng.shuffle(pieces)
    pieces = [*fixed, *pieces]
    rng.shuffle(pieces)
    ready = sum(minutes for _, _, minutes, state, _ in pieces if state == "ready")
    assert ready > 80, ready
    save("repertoire", [
        "What is in the folders",
        "G. Tudor, January. Minutes as we sing them, not as the record does.",
        "",
        "Title | By | Minutes | State | Language | Parts | With",
        *(f"{title} | {by} | {minutes:.1f} | {state} | {language} | {rng.choice(['SATB', 'SATB', 'SSATB', 'SAB'])} | "
          f"{rng.choice(['piano', 'piano', 'alone', 'organ or piano'])}" for title, by, minutes, state, language in pieces),
    ])
    print("repertoire: minutes ready", ready)


def copying():
    rng = random.Random(302)

    def row(r):
        copies = r.choice([10, 20, 25, 30, 40, 50, 60])
        weeks = r.choice([4, 6, 8, 10, 12])
        return (f"{r.choice(['Marlow & Finch', 'Usk Valley Music', 'Corvane Editions', 'Harp Lane Press', 'Tide Music'])} | {copies} | {weeks} | "
                f"{round(copies * weeks * r.uniform(0.17, 0.24))} | {r.choice([6, 7, 8, 9, 12])} | {r.choice([4, 6, 7, 9])} | "
                f"{r.choice(['score', 'score and piano part', 'score and parts'])}")

    save("copying", fill(rng, [
        "Photocopies of music: what a choir may do",
        "A guide for amateur groups. It is no legal advice.",
        "",
        "- Music is protected for 70 years after the death of whoever wrote it last, and the printed page for 25 years more.",
        "- A copy for every singer of a piece that is protected needs the publisher's leave, also when nobody pays to listen.",
        "- Having bought one copy gives no right to copy it. Words set to music have rights of their own.",
        "- Allowed: a copy of one page to turn it more easily, and a copy to replace a lost one a few days before a concert, if "
        "the lost one is bought afterwards.",
        "- Most publishers hire out sets by the week. A set goes back complete; lost copies are charged one by one.",
        "- Singing in public is another right again. The place often has a licence for it, but the society that collects still wants "
        "to know what was sung.",
        "",
        "Sets for hire, in pounds",
        "Publisher | Copies | Weeks | Hire | Each lost copy | Post | What",
    ], ["Corvane Editions | 40 | 8 | 62 | 9 | 7 | score and piano part"], row, 5700),
        "https://www.singtogether.example/guides/photocopies", "Photocopies of music")


def licence():
    rng = random.Random(303)

    def row(r):
        place = r.choice(["village hall", "church", "school", "sports club", "field", "library", "chapel", "barn", "marquee"])
        people = r.choice([60, 80, 120, 150, 200, 240, 300, 450, 499])
        return (f"{r.randint(1000, 1999)} | {place} | {r.choice(['concert', 'quiz', 'wedding', 'fair', 'dance', 'play', 'supper'])} | {people} | "
                f"{r.choice(['11:00-15:00', '12:00-18:00', '18:00-23:00', '19:00-23:00', '17:00-22:00'])} | {r.randint(5, 40)} | "
                f"{r.choice(['allowed', 'allowed', 'allowed', 'refused, too late', 'allowed, no music after 23:00'])}")

    save("licence", fill(rng, [
        "Alcohol at a small event",
        "Notice of a temporary event, for up to 499 people.",
        "",
        "- To sell alcohol for one evening you send a notice to the council. It costs 21 pounds.",
        "- It has to be there at least ten working days before, the day it arrives and the day of the event not counted.",
        "- A glass that is included in the price of a ticket is a sale. So is a glass against a donation that is expected.",
        "- A glass given to everybody, ticket or not, with no box beside it, is no sale.",
        "- Whoever owns the place can forbid it, whatever the council says.",
        "- Tea, coffee and cakes need no notice. A list of what is in the cakes stands beside them.",
        "",
        "Notices of the past quarter",
        "Number | Place | Event | People | Hours | Days before | Result",
    ], [], row, 5500),
        "https://www.borderscouncil.example/licences/temporary-events", "Alcohol at a small event")


def risers():
    rng = random.Random(304)
    rows = []
    for singers in range(16, 73, 2):
        for steps in (2, 3, 4):
            wide = singers / (steps + 1) * 0.55
            rows.append(f"{singers} | {steps} | {20 if singers == 38 else rng.choice([20, 20, 40])} | {wide:.1f} | {steps * 0.8 + 0.6:.1f} | "
                        f"{'straight' if wide < 5 else 'curved'} | {round(wide / 2 + 0.5) * steps} | {rng.randint(55, 70)} kg | "
                        f"{'rail at the back' if steps > 2 else 'none'} | {rng.choice(['oak', 'grey', 'black'])}")
    save("risers", [
        "Steps for choirs: which set for how many",
        "Every singer has 55 cm. The front row stands on the floor.",
        "",
        "- Heads of one row should look over the shoulders of the row before. Steps of 20 cm do for grown-ups, 40 cm for a children's choir behind them.",
        "- In a stone room bring the choir forward, out of the arch: what is sung under the arch stays there.",
        "- A curve lets the ends hear each other. Turn the outer pieces inwards by 15 degrees and leave the piano on the open side.",
        "- Low voices in the back row carry over the others; high voices need no height.",
        "- Leave a hand's width between the last step and the wall, and tape the cables.",
        "- With four hands a set of three steps stands in forty minutes.",
        "",
        "Singers | Steps | Rise cm | Width m | Depth m | Form | Pieces | A piece | Safety | Finish",
        *rows,
    ], "https://www.choirsteps.example/sizes", "Steps for choirs")


def warmups():
    rng = random.Random(305)
    what = ["sigh from high to low", "hum on m, five notes", "lips loose, sliding", "count to eight on one breath", "ng to ah", "shoulders up and drop",
            "yawn with closed mouth", "vee-vay-vah on one note", "octave, soft", "scale on noo", "zz like a bee, long", "chew and hum",
            "repeat after me, short words", "breathe in for four, out for eight", "thirds on mee-meh", "round in three parts"]
    rows = []
    while sum(len(line) + 1 for line in rows) < 5700:
        line = (f"{rng.choice(what)} | {rng.choice(['body', 'breath', 'sound', 'range', 'ears', 'words'])} | {rng.choice(['C', 'D', 'E flat', 'F', 'G', 'A'])} | "
                f"{rng.choice([3, 4, 5, 6, 8])} | {rng.choice([1, 1, 2, 2, 3])} | {rng.choice(['all', 'all', 'high voices', 'low voices'])} | "
                f"{rng.choice(['yes', 'yes', 'gently', 'no'])}")
        if line not in rows:
            rows.append(line)
    save("warmups", [
        "Warm-ups for a mixed choir",
        "Choose one of each kind, in this order: body, breath, sound, range, ears, words. Ten minutes are enough.",
        "",
        "With a cold in the house keep to the middle of the voice, sing softly but never whisper, and leave out everything that "
        "goes above E. Whoever coughs marks along with the lips. Warm water stands on the table; ice stays out of it. Open a window "
        "between the halves of a rehearsal.",
        "",
        "Exercise | Kind | Starts on | Times | Minutes | Who | With a cold",
        *rows,
    ], "https://www.singtogether.example/guides/warm-ups", "Warm-ups for a mixed choir")


# n04, the novel

def chapters():
    rng = random.Random(401)
    titles = ["The Slip", "Coffee for Six", "The Knee", "One Constable", "A Call from the Mainland", "Nets", "The Other Ferry", "What the Priest Said",
              "Candles", "The Boat Shed", "Low Voices", "Another Call", "Rope", "Crates", "The Widow's Kitchen", "Diesel", "The Dog on the Pier", "Fog Signal",
              "The Lighthouse Stairs", "Old Maps", "The Choir Loft", "The Third Call", "Magnet Fishing", "The Log", "A Coat in the Hall", "Shallow Ground",
              "The Harbourmaster", "The Skerry", "Engines Off", "Two Lamps", "What Jonna Kept", "The Letter", "Ebb", "The Last Crossing"]
    notes = {3: "knee hurt on the pier steps", 5: "Anders phones", 8: "priest lies about the key", 9: "false trail, priest", 12: "Anders phones again", 14: "smuggling",
             16: "smuggling, ends here", 17: "the dog dies", 19: "Runa runs up the stairs", 22: "Anders phones, brings up the letter", 23: "finds the handle",
             24: "too long", 28: "how does the boat get back?", 32: "Anders gives her the letter", 34: "epilogue?"}
    words = {14: 3150, 16: 2750}
    rows, total = [], 0
    for number, title in enumerate(titles, 1):
        count = words.get(number) or (rng.randrange(3000, 3900, 10) if 13 <= number <= 22 else rng.randrange(2300, 3000, 10))
        total += count
        seen = "Runa" if number % 5 else rng.choice(["Jonna", "the constable"])
        rows.append(f"{number} | {title} | {seen} | {1 + number // 4} | {rng.choice(['morning', 'noon', 'evening', 'night'])} | "
                    f"{rng.choice(['harbour', 'village', 'north side', 'church', 'at sea', 'Runa’s house', 'lighthouse'])} | {count:,} | "
                    f"{rng.choice(['first draft', 'first draft', 'rewritten', 'half rewritten'])} | {notes.get(number, '-')}")
    save("chapters", [
        "SKARVOY, draft 1, chapter by chapter",
        "Day 1 is the day he is found. Words counted by the program, notes are mine.",
        "",
        "No | Title | Seen by | Day | When | Where | Words | State | Note",
        *rows,
        "",
        f"All chapters: {total:,} words",
        "",
        "Day 1, who is where, so that nobody is in two places",
        "Hour | Who | Where | Seen by",
        *(f"{hour}:00 | {who} | {rng.choice(['harbour', 'church', 'shop', 'at home', 'boat shed', 'pier', 'on the hill', 'school'])} | "
          f"{rng.choice(['nobody', 'Jonna', 'the postwoman', 'half the village', 'the constable', 'two fishermen'])}"
          for hour in (7, 9, 11, 13, 15, 17, 19, 21) for who in ("Runa", "Siv", "Eskil", "the priest")),
        "",
        "Who is who: Runa Falk, detective. Osk Tveit, ferryman, dead. Siv, brings coffee, wife of the harbourmaster. Jonna, eleven, fishes with a magnet. "
        "Eskil, Runa's brother, repairs engines. Anders, was married to Runa. The priest, has a key to the boat shed. The constable, no name yet. The dog, "
        "three different names in three chapters, choose one.",
        "",
        "Things to look up: tides in October. Who runs a murder case on an island. How long blood stays on galvanised metal in salt water. What a ferryman earns. "
        "If a light buoy can be moved by one person with a small boat, and how far. Fog, how it is signalled when there is no horn. What the inside of a lighthouse "
        "smells like. When a ferry has to write in its log and who may read it.",
        "",
        "What must not change: it is always October. Nobody on the island locks a door until chapter 25. The last ferry leaves at 18:40, and whoever misses it stays the "
        "night. The harbour has eleven boats and everybody knows the sound of each. Runa never says that she is afraid. There is no love story, and there will be none.",
        "",
        "Readers of draft 1 said: slow in the middle. Too many people with a secret. The coffee is good. The harpoon is not.",
    ])
    print("chapters: words", total)


def tides():
    base = datetime.datetime(2026, 10, 10, 6, 2)
    step = datetime.timedelta(hours=12, minutes=25)
    lows = sorted(base + step * n for n in range(-20, 44))
    rng = random.Random(402)
    rows = []
    for low in lows:
        if low.month != 10 or low.year != 2026:
            continue
        distance = abs((low - base).total_seconds()) / 86400 % 14.8
        spring = 1 - min(distance, 14.8 - distance) / 7.4
        depth = 1.1 - 0.7 * spring + rng.uniform(-0.04, 0.04)
        high = low + datetime.timedelta(hours=6, minutes=rng.randint(8, 16))
        rows.append(f"{low:%a %d %b} | {low:%H:%M} | {depth:.1f} m | {high:%H:%M} | {3.0 + 1.2 * spring + rng.uniform(-0.1, 0.1):.1f} m | "
                    f"{'springs' if spring > 0.75 else 'neaps' if spring < 0.25 else '-'} | {rng.randint(985, 1031)} | "
                    f"{low + datetime.timedelta(minutes=40):%H:%M} | "
                    + (f"{low - datetime.timedelta(minutes=90):%H:%M} to {low + datetime.timedelta(minutes=90):%H:%M}" if round(depth, 1) < 0.6 else "covered"))
    save("tides", [
        "Hvaldur harbour, tides in October 2026",
        "Local time. Heights above chart datum. Wind from the north holds the water back and makes low water later by up to 20 minutes.",
        "",
        "The north slips dry out when low water is under 0.6 m; for about an hour and a half before and after it the stones can be walked on. "
        "They are covered with weed up to the mark of the last spring tide.",
        "",
        "Low water of | At | Height | Next high | Height | Moon | Pressure of last year | Stream turns | North slip dry",
        *rows,
        "",
        "Slack lasts about a quarter of an hour at springs and twice that at neaps. In the sound between the island and the skerries the stream turns "
        "forty minutes later than on the shore, and runs at up to four knots. Small boats cross at slack or not at all.",
    ], "https://www.hvaldurhavn.example/tides/2026-10", "Tides in October")
    morning = [low for low in lows if low.month == 10 and 5 <= low.hour <= 6 and abs(low.hour * 60 + low.minute - 360) <= 25]
    print("tides: low water near six on", [f"{low:%a %d %H:%M}" for low in morning])


def procedure():
    rng = random.Random(403)

    def row(r):
        return (f"{r.choice(['Storvik', 'Hvaldur', 'Nesoy', 'Torsund', 'Lyngholm', 'Grasoy', 'Kvalnes'])} | {r.choice([140, 220, 310, 480, 650, 900, 1300])} | "
                f"{r.choice([0, 1, 1, 1, 2, 3])} | {r.choice(['boat', 'helicopter', 'ferry'])} | {r.randint(2, 26)} h | {r.choice(['sudden death', 'fire', 'assault', 'missing person', 'theft', 'accident at sea'])} | "
                f"{r.randint(1994, 2024)} | {r.choice(['solved', 'solved', 'open', 'no crime'])}")

    save("procedure", fill(rng, [
        "When something serious happens on an island",
        "How the police work where there is one constable or none.",
        "",
        "- The constable on the spot closes the place off, writes down who was there, and moves nothing. He questions nobody formally.",
        "- The serious crime team of the mainland takes over, as a rule within 24 hours; bad weather has made it three days.",
        "- Until then the constable may ask a retired officer or a doctor who lives there to help him. What they note counts as evidence if it is signed.",
        "- The post-mortem is done at the regional hospital, never on the island. The pathologist comes over only when the body cannot be moved.",
        "- The harbour log is public for thirty years back. The person who keeps it has to show it the same day.",
        "- The next of kin are told in person, not by telephone.",
        "",
        "Cases, how long the team took to arrive",
        "Island | People | Constables | Came by | After | What | Year | Outcome",
    ], [], row, 5600),
        "https://www.kystpoliti.example/how-we-work/islands", "Islands")


def almanac():
    rng = random.Random(404)
    rows = []
    day = datetime.date(2026, 9, 21)
    while day <= datetime.date(2026, 12, 14):
        n = (day - datetime.date(2026, 9, 21)).days
        rise = 6 * 60 + 58 + n * 2.35
        fall = 19 * 60 + 14 - n * 2.6
        if day >= datetime.date(2026, 10, 25):
            rise, fall = rise - 60, fall - 60
        age = (n + 10) % 29.5
        lit = round(50 - 50 * __import__("math").cos(age / 29.5 * 6.28318))
        moon = (17 * 60 + (age - 14.7) * 49) % 1440

        def clock(minutes):
            return f"{int(minutes) // 60 % 24:02d}:{int(minutes) % 60:02d}"

        rows.append(f"{day:%d %b} | {clock(rise - 41 - n * 0.08)} | {clock(rise)} | {clock(fall)} | {clock(fall + 41 + n * 0.08)} | "
                    f"{clock(moon)} | {lit}% | {rng.randint(3, 13)} | {rng.randint(8, 13)} | {rng.randint(0, 5)}")
        day += datetime.timedelta(days=1)
    save("almanac", [
        "Almanac for Hvaldur, autumn 2026",
        "Local time, summer time until 24 October. First and last light are when one can read a newspaper outdoors.",
        "",
        "In a clear night with the moon more than two thirds full a boat is seen at half a mile, without a moon at fifty metres. Air and water are the "
        "averages of ten years. Fog comes mostly before the frost, when a warm wind from the south blows over water that is already cold, and it "
        "lifts between nine and eleven.",
        "",
        "Day | First light | Sunrise | Sunset | Last light | Moonrise | Lit | Air | Water | Hours of fog",
        *rows,
    ], "https://www.hvaldurhavn.example/almanac/2026", "Almanac")


def style():
    rng = random.Random(405)
    left = ["double quotes, comma inside", "single quotes inside double", "dash for a broken line", "three dots for a voice that fades", "new speaker, new line",
            "said, not exclaimed", "thoughts without quotes", "a pause as a sentence", "a question without a verb after it", "a name in the first line only",
            "action before speech, full stop", "speech before action, full stop"]
    rows = []
    while sum(len(line) + 1 for line in rows) < 5400:
        line = (f"{rng.randint(1, 9)}.{rng.randint(1, 30)} | {rng.choice(left)} | {rng.choice(['always', 'mostly', 'by feel', 'never two in a row'])} | "
                f"{rng.choice(['fiction', 'crime', 'all books', 'young readers'])} | {rng.choice(['editor', 'author', 'proofreader'])} | {rng.randint(2009, 2025)}")
        if line not in rows:
            rows.append(line)
    save("style", [
        "House rules: how people talk on the page",
        "For authors, before a manuscript goes to the editor.",
        "",
        '1. Speech stands in double quotes. The comma or the full stop goes before the closing quote: "It was here," she said.',
        '2. After a question mark there is no comma, and the verb stays small: "Here?" she asked.',
        '3. When something is done and nothing is said about speaking, it is a sentence of its own: "Here." She pointed at the rope.',
        '4. When she stops in the middle of a sentence and goes on, commas on both sides: "It was," she said, "always here."',
        "5. Speech over several paragraphs: open the quotes in each, close them only in the last.",
        "6. A dash breaks a line off, three dots let it fade. Not more than one of either on a page.",
        "7. Numbers up to a hundred are written out when somebody says them.",
        "8. What is shouted gets no capitals.",
        "",
        "Rule by rule",
        "No | Rule | When | For | Who decides | Since",
        *rows,
    ], "https://www.skjaerforlag.example/authors/speech", "House rules")


# n05, mugs by post

def platforms():
    rng = random.Random(501)

    def row(r):
        market = r.choice([True, False])
        name = (r.choice(["Mercado", "Praça", "Banca", "Feira", "Bazar", "Tenda"]) + " " + r.choice(["do Sul", "Livre", "Azul", "Aberta", "das Mãos", "Real", "Central"]))
        return (f"{name} | {'marketplace' if market else 'own shop'} | {'0' if market else r.choice([9, 15, 19, 25, 29, 39, 49])} | "
                f"{r.choice([5, 6, 8, 9, 10, 12, 15]) if market else 0}% | {r.choice(['0.10', '0.20', '0.25', '0.30']) if market else '0'} | "
                f"{r.choice([1.4, 1.9, 2.4, 2.9]) if not market else 'in the fee'}{'%' if not market else ''} | {r.choice([3, 7, 14, 30])} days | {r.choice(['yes', 'no'])}")

    save("platforms", fill(rng, [
        "Selling crafts: what the platforms take",
        "In euros. The fee is a share of the price with postage. Card is what the bank takes.",
        "",
        "On a marketplace people look for a thing and find you by chance. An own shop looks the way you want, and nobody comes unless you bring them. "
        "Most makers begin on a marketplace and open a shop of their own beside it later.",
        "",
        "Name | Kind | A month | Fee | A listing sold | Card | Pays after | Photos checked",
    ], ["Feira Nova | marketplace | 0 | 6.5% | 0.20 | in the fee | 7 days | yes", "Lojinha | own shop | 29 | 0% | 0 | 1.9% | 3 days | no"], row, 4300),
        "https://www.maosaobra.example/plataformas", "What the platforms take")


def couriers():
    rng = random.Random(502)

    def row(r):
        name = r.choice(["Falcão", "Garça Encomendas", "Pardal", "Melro Rápido", "Cegonha"])
        kg = r.choice([1, 2, 5, 10])
        zone = r.choice(["Portugal", "Portugal", "Spain", "islands", "Germany", "Italy"])
        price = {"Portugal": 5.2, "Spain": 7.4, "islands": 8.8, "Germany": 11.9, "Italy": 12.3}[zone] + kg * 0.55 + r.uniform(0, 1.8)
        if zone == "Portugal" and kg <= 2:
            price = max(price, 6.2)
        return (f"{name} | {zone} | {kg} kg | {price:.2f} | {r.choice(['at home', 'counter', 'counter'])} | "
                f"{r.choice(['0', '50', '100'])} | {r.choice(['yes', 'no', 'no'])} | {r.choice([1, 2, 3, 4, 6])}")

    save("couriers", fill(rng, [
        "Parcels: prices for small senders",
        "In euros with VAT, for one parcel. Cover is what is paid for a parcel that is lost or arrives broken.",
        "",
        "Read what the cover leaves out. Several firms take ceramics and glass, but pay nothing when they break: in the table that is \"no\" under Ceramics.",
        "",
        "Firm | To | Up to | Price | Handed in | Cover | Ceramics | Days",
    ], ["Rola | Portugal | 2 kg | 4.35 | counter | 50 | no | 2", "Rola | Spain | 2 kg | 6.90 | counter | 50 | no | 4",
        "Andorinha | Portugal | 2 kg | 5.90 | at home | 100 | yes | 1", "Andorinha | Spain | 2 kg | 8.40 | at home | 100 | yes | 3",
        "Andorinha | Germany | 2 kg | 12.40 | at home | 100 | yes | 4"], row, 4300),
        "https://www.comparaenvios.example/pequenos", "Parcels for small senders")


def lab():
    rng = random.Random(503)
    limits = {"lead": 4.0, "cadmium": 0.3}
    rows = []
    for glaze, high in (("blue", False), ("green", False), ("red", True)):
        for piece in (1, 2, 3):
            for metal in ("lead", "cadmium", "cobalt", "barium", "copper"):
                for run in ("first", "second"):
                    if metal == "cadmium":
                        value = 0.47 + rng.uniform(-0.03, 0.03) if high else rng.uniform(0.01, 0.05)
                    elif metal == "lead":
                        value = rng.uniform(0.05, 0.4)
                    else:
                        value = rng.uniform(0.02, 0.9)
                    limit = limits.get(metal)
                    verdict = "-" if limit is None else ("over" if value > limit else "under")
                    rows.append(f"{glaze} | {piece} | {metal} | {run} | {value:.2f} | {limit if limit else '-'} | {verdict}")
    save("lab", [
        "Laboratório Cerâmico do Oeste, report LC-4471",
        "Three glazes on cups, three pieces of each, filled with vinegar of 4% for 24 hours at 22 degrees. Results in milligrams a litre.",
        "",
        "Summary",
        "- blue: lead and cadmium under the limit on all pieces",
        "- green: lead and cadmium under the limit on all pieces",
        "- red: lead under the limit; cadmium 0.47 on average, over the limit of 0.3 for cups and bowls",
        "",
        "The report is valid for the glaze, the clay and the firing named on the order. A new recipe or another temperature needs a new test. "
        "A sample is three pieces and costs 85 euros.",
        "",
        "Glaze | Piece | Metal | Reading | mg a litre | Limit | Result",
        *rows,
    ])


def packaging():
    rng = random.Random(504)

    def row(r):
        kg = r.choice([1, 2, 3, 5, 8, 10, 15, 20, 30, 50])
        return (f"{r.choice(['Grünkreis', 'Karton Dual', 'Rücklauf', 'Zweitakt', 'Sammelring'])} | {r.choice(['cardboard', 'plastic', 'glass', 'wood', 'moulded pulp'])} | {kg} kg | "
                f"{max(39, 24 + kg * r.uniform(0.9, 2.1)):.2f} | {r.choice([12, 12, 24])} | {r.choice(['yes', 'no'])}")

    save("packaging", fill(rng, [
        "Parcels to Germany: the packaging law",
        "For makers from other countries who send to private people.",
        "",
        "- Whoever fills a parcel for a private person in Germany pays for the recycling of the box, the paper and the filling.",
        "- First you enter yourself in the national packaging register. That is free and gives you a number.",
        "- Then you take a contract with one of the recycling systems, by kind and by weight, for a year.",
        "- Both are done before the first parcel. There is no smallest amount: it holds from one parcel a year.",
        "- Every year you report what you sent, to the register and to the system, with the same figures.",
        "- A marketplace has to block sellers who show no number. The fine goes up to 100,000 euros.",
        "",
        "What the systems ask, the smallest contracts",
        "System | Material | Up to | Euros a year | Months | Renews itself",
    ], [], row, 4200),
        "https://www.versandhilfe.example/verpackung", "Parcels to Germany")


def kilnlog():
    rng = random.Random(505)
    rows, bad = [], {"top": [0, 0], "middle": [0, 0], "bottom": [0, 0]}
    number = 212
    day = datetime.date(2026, 8, 29)
    while sum(len(line) + 1 for line in rows) < 6000:
        for shelf in ("top", "middle", "bottom"):
            peak = {"top": 1228, "middle": 1232, "bottom": 1249}[shelf] + rng.randint(-4, 4)
            pieces = rng.randint(9, 16)
            seconds = rng.randint(0, 1) if shelf != "bottom" else rng.randint(2, 5)
            bad[shelf][0] += seconds
            bad[shelf][1] += pieces
            fault = "-" if not seconds else rng.choice(["glaze ran", "pinholes", "glaze ran", "warped"] if shelf == "bottom" else ["pinholes", "crawling"])
            rows.append(f"{number} | {day:%d/%m} | {shelf} | {rng.choice(['blue', 'green', 'honey', 'blue'])} | {peak} | {rng.choice([10, 15, 15, 20])} min | "
                        f"{rng.randint(9, 12)} h | {pieces} | {seconds} | {fault}")
        number += 1
        day += datetime.timedelta(days=rng.choice([2, 3]))
    save("kilnlog", [
        "Kiln log, autumn",
        "Glaze firings only. Peak read with a cone and a probe on each shelf. Hold is the time at the peak, cooling until 90 degrees.",
        "",
        "Programme: 80 degrees an hour to 600, 150 to 1,100, 60 to the peak, hold, then off. Aim 1,230. The lid stays shut until 90. "
        "New elements in May. The probe of the bottom shelf was checked against ice and boiling water on 5 September: right.",
        "",
        "Firing | Day | Shelf | Glaze | Peak | Hold | Cooling | Pieces | Seconds | Fault",
        *rows,
    ])
    print("kiln: seconds by shelf", {shelf: f"{a}/{b}" for shelf, (a, b) in bad.items()})


def lastdays():
    rng = random.Random(506)
    zones = ["Lisbon", "Porto", "Braga", "Faro", "Évora", "Coimbra", "Azores", "Madeira", "Madrid", "Barcelona", "Seville", "Valencia", "Bilbao", "Canaries", "Balearics"]
    firms = ["Andorinha", "Rola", "Falcão", "Garça Encomendas", "Pardal", "Melro Rápido", "Cegonha"]
    rows = []
    for zone in zones:
        far = {"Azores": 6, "Madeira": 5, "Canaries": 6, "Balearics": 4}.get(zone, 3 if zone in ("Madrid", "Barcelona", "Seville", "Valencia", "Bilbao") else 1)
        for firm in firms:
            normal = 21 - far - rng.randint(0, 2)
            rows.append(f"{zone} | {firm} | {normal} Dec | {min(normal + 2, 22)} Dec | {rng.choice(['12:00', '14:00', '16:00', '17:00'])} | "
                        f"{rng.choice(['0', '1.50', '2.00', '3.50'])} | {rng.choice(['yes', 'no'])}")
    save("lastdays", [
        "Last days for parcels before Christmas 2026",
        "A parcel handed over by the day and hour named arrives on 24 December at the latest, as the firms promise it. Nobody pays if it does not.",
        "",
        "From the last week of November on all firms run a day behind on Mondays. The mountains and the islands lose another day in bad weather. "
        "What goes to an office arrives by the 22nd or not until January. Express goes on Saturdays only where the last column says so.",
        "",
        "To | Firm | Normal | Express | Until | Surcharge | Saturday",
        *rows,
    ], "https://www.comparaenvios.example/natal-2026", "Last days before Christmas")


# n06, the under-twelves

GIRLS = ["Nele", "Jule", "Frieda", "Mila", "Ida", "Tomke", "Lotte", "Merle", "Pia", "Hanna", "Stine", "Greta", "Leni"]


def attendance():
    rng = random.Random(601)
    chance = {"Nele": 1.0, "Jule": 0.97, "Frieda": 0.96}
    came = {girl: 0 for girl in GIRLS}
    friday = {girl: [0, 0] for girl in GIRLS}
    rows, day = [], datetime.date(2025, 9, 3)
    while day <= datetime.date(2026, 2, 20):
        if day.weekday() in (2, 4) and not datetime.date(2025, 12, 20) <= day <= datetime.date(2026, 1, 6):
            marks = []
            for girl in GIRLS:
                odds = chance.get(girl, 0.78)
                if girl in ("Ida", "Tomke"):
                    odds = 0.95 if day.weekday() == 4 else 0.0
                here = rng.random() < odds
                came[girl] += here
                friday[girl][0 if day.weekday() == 2 else 1] += here
                marks.append("x" if here else rng.choice(["-", "ill", "-"]))
            rows.append(f"{day:%d.%m.%y} | {'Wed' if day.weekday() == 2 else 'Fri'} | " + " | ".join(marks) + f" | {rng.choice(['hall 1', 'hall 1', 'hall 2'])} | {marks.count('x')} | {rng.choice(['passing', 'shooting', 'running', 'a game', 'defence'])}")
        day += datetime.timedelta(days=1)
    best = sorted(came, key=came.get, reverse=True)[:3]
    assert set(best) == {"Nele", "Jule", "Frieda"}, came
    assert friday["Ida"][0] == friday["Tomke"][0] == 0
    save("attendance", [
        "Attendance, girls under twelve, from September",
        "x there, - not there, ill told us. Wednesday and Friday at 17:00.",
        "",
        "Day | On | " + " | ".join(GIRLS) + " | Where | Came | Mostly",
        *rows,
        "",
        "Notes for whoever comes after me: the ball cupboard sticks, kick it low on the left. The key of the hall is with the caretaker. Two of the balls are "
        "too big and belong to the boys. The first aid box was filled in January. Say the names at the start, the quiet ones like it. Ten minutes of tag "
        "at the beginning and nobody asks when it ends. Referees of that age group are fifteen themselves, be kind to them and make the girls shake hands "
        "with them. Parents stay behind the line, I had to say it every autumn, and it is best said before the first match and not in the middle of it. "
        "In winter hall 2 is colder than the street, let them keep their jackets on for the first five minutes. Water and not lemonade. Write to the parents once a "
        "month and never at night, or they answer at night. When two of them quarrel, give them one ball between them. Good luck, they are a lovely lot.",
    ])


def rules():
    rng = random.Random(602)

    def row(r):
        return (f"{r.choice(['Husby', 'Glücksburg', 'Harrislee', 'Tarp', 'Schleswig', 'Leck', 'Satrup', 'Handewitt'])} | {r.choice(['Husby', 'Glücksburg', 'Harrislee', 'Tarp', 'Leck', 'Satrup'])} II | "
                f"{r.randint(3, 27)}:{r.randint(3, 27)} | {r.randint(0, 9)} | {r.randint(0, 4)} | {r.choice(['-', '-', '-', 'warned: zone', 'time-out x2'])} | {r.randint(18, 95)}")

    save("rules", fill(rng, [
        "Girls and boys under twelve: how we play",
        "District handball association, this season.",
        "",
        "- Two halves of 20 minutes, ten minutes between them.",
        "- Six on the field and one in goal. Up to 14 names on the sheet. Everybody on the sheet has to play.",
        "- Ball of size 0 for the girls, 1 for the boys.",
        "- Defence is girl against girl, at least from the middle line. A zone in front of the goal area is not allowed: first a word, then a penalty throw.",
        "- No two-minute suspension for the whole team's fault; whoever is sent off is replaced after two minutes.",
        "- Each half another girl may stand in goal. She wears a shirt of another colour.",
        "- One time-out for each team in each half.",
        "- The result is written down, there is no table until March.",
        "- A coach needs no licence in the first season, but a certificate of good conduct.",
        "",
        "Matches of the autumn",
        "Home | Guests | Result | Penalties | Time-outs | Remarks | People watching",
    ], [], row, 5600),
        "https://www.handballnord.example/jugend/e", "How we play")


def vans():
    rng = random.Random(603)

    def row(r):
        seats = r.choice([5, 7, 8, 9, 9, 16])
        day = round(38 + seats * r.uniform(4.6, 7.2))
        if seats == 9:
            day = max(day, 82)
        return (f"{r.choice(['Fördevan', 'Nordmobil', 'Autohof Jensen', 'Hansen & Co', 'Küstencar'])} | {seats} | {day} | {r.choice([150, 200, 300, 400])} | "
                f"{r.choice(['0.18', '0.22', '0.25'])} | {r.choice([500, 750, 1000])} | {r.choice(['yes', 'yes', 'on request', 'no'])} | {r.choice([21, 23, 25])} | {r.choice(['yes', 'no'])}")

    save("vans", fill(rng, [
        "Vans for groups, Flensburg",
        "In euros a day with VAT. Km are the ones included each day, beyond that each costs what the next column says.",
        "",
        "Up to nine seats, the one behind the wheel included, an ordinary licence is enough. Children under 150 cm need a booster: clubs "
        "borrow them from us for nothing if they say so when they book. Fetch the van the evening before from 17:00 without paying for that day. "
        "Abroad only where the column says yes.",
        "",
        "Firm | Seats | A day | Km | Km more | Excess | Abroad | Age from | Tow bar",
    ], ["Fördevan | 9 | 78 | 300 | 0.18 | 500 | yes | 21 | no"], row, 5600),
        "https://www.gruppenfahrt.example/flensburg/busse", "Vans for groups")


def matchplan():
    rng = random.Random(604)
    teams = ["Flensburg Girls", "Kolding Nord", "Vejle Piger", "Harrislee", "Aabenraa", "Ribe IF", "Odder", "Esbjerg Syd", "Haderslev", "Skive", "Varde", "Tarp", "Horsens", "Billund"]
    rows, ours = [], []
    for day in ("Sat", "Sun"):
        minute = 9 * 60
        while minute < 19 * 60:
            for hall in ("A", "B"):
                pool = teams[1:]
                home, away = rng.sample(pool, 2)
                key = (day, minute, hall)
                if key in (("Sat", 630, "B"), ("Sat", 870, "A"), ("Sun", 540, "A"), ("Sun", 780, "B")):
                    home = teams[0]
                    ours.append(f"{day} {minute // 60:02d}:{minute % 60:02d} hall {hall} against {away}")
                rows.append(f"{day} | {minute // 60:02d}:{minute % 60:02d} | {hall} | {rng.choice(['group 1', 'group 2', 'group 3']) if home != teams[0] else 'group 2'} | "
                            f"{home} | {away} | {rng.choice(['2 x 12', '2 x 12', '2 x 15'])} min | {rng.choice(['M. Holm', 'J. Friis', 'A. Lund', 'S. Bech', 'K. Dam'])} | {rng.choice(['red', 'blue', 'yellow'])}")
            minute += 30
    save("matchplan", [
        "Whitsun tournament Kolding, girls under twelve",
        "Halls A and B are next to each other, five minutes on foot from the school. Be at the hall 20 minutes before.",
        "",
        "Bibs lie on the scorers' table for the team named second. The clock is not stopped. In the groups a draw stays a draw. Places are "
        "played for on Monday morning, that plan hangs in the canteen on Sunday evening.",
        "",
        "Day | At | Hall | Group | First | Second | Length | Referee | Bibs",
        *rows,
    ])
    print("matchplan:", ours)


def drills():
    rng = random.Random(605)
    names = ["tag in pairs", "pass and follow", "three against two", "shoot from the line", "bounce through the gate", "catch in the jump", "mirror your partner", "steal it back",
             "run round the cones", "throw at the crossbar", "two lines, one ball", "numbers called out", "fake and go", "wing to wing", "goalkeeper starts it", "last one back"]
    rows = []
    while sum(len(line) + 1 for line in rows) < 5500:
        line = (f"{rng.choice(names)} | {rng.choice(['warm up', 'passing', 'shooting', 'defence', 'play'])} | {rng.randint(4, 14)} | {rng.choice([5, 8, 10, 12, 15])} | "
                f"{rng.choice(['one ball each', 'one for two', 'one for all'])} | {rng.choice(['easy', 'middle', 'hard'])} | {rng.choice(['half field', 'goal area', 'whole field', 'a corner'])}")
        if line not in rows:
            rows.append(line)
    save("drills", [
        "Drills for girls and boys of ten and eleven",
        "Nobody waits longer than thirty seconds. If a line gets long, make two of it.",
        "",
        "Before a tournament do nothing new. Take four things they can do, make them quicker, and end with a game. Every girl should have "
        "thrown at the goal ten times when she goes home. Praise the pass, not only the goal. In the last training stop a little early.",
        "",
        "Name | For | Girls | Minutes | Balls | Level | Where",
        *rows,
    ], "https://www.kinderhandball.example/uebungen", "Drills")


# n07, the library's exam

def call():
    rng = random.Random(701)
    law = ["The constitution", "The statute of autonomy", "The provincial council", "Administrative procedure", "Contracts of the administration", "Public employees",
           "Equality", "Data protection", "The budget", "Health and safety at work"]
    library = ["What a library is and does", "Kinds of libraries", "The library system of Galicia", "The law on libraries", "Buildings and rooms", "Building the collection", "Selecting and buying",
               "Stock-taking and weeding", "Cataloguing: the rules", "The record and its areas", "Headings and authorities", "Classification: the UDC", "Subject headings", "MARC",
               "Shelving", "Lending", "Lending between libraries", "The information desk", "Children's library", "Reading clubs", "Local collection", "Newspapers and journals",
               "Sound and film", "Library programs", "The catalogue on the web", "Preservation", "Incunabula and old prints", "Bookbinding", "History of the book", "History of writing", "Statistics and quality",
               "Marketing", "Users with special needs", "E-books", "Repositories", "Watermarks and paper", "Copyright", "Professional ethics"]
    topics = [*law, *library[:20], "Incunabula and old prints", *library[20:24], "Watermarks and paper", *library[24:26]]
    assert len(topics) == 38
    assert topics[30].startswith("Incunabula") and topics[35].startswith("Watermarks"), (topics[30], topics[35])
    rows = [f"{n} | {topic} | {'common' if n <= 10 else 'special'} | {rng.randint(12, 34)} | {rng.randint(2014, 2026)} | "
            f"{rng.choice(['reader of the province', 'text of the law', 'reader and the law', 'reader, last chapter', 'manual in the reading room'])}" for n, topic in enumerate(topics, 1)]
    save("call", [
        "Call for six library assistants, provincial library, Lugo",
        "Provincial gazette, 9 April 2026",
        "",
        "1. Six posts: five open, one kept for persons with a disability.",
        "2. Applications within twenty working days, until 8 May 2026, with the fee of 14.60 euros.",
        "3. First part: a test of 80 questions with four answers each, in 90 minutes. A wrong answer takes off a quarter of a right one, a blank one nothing. "
        "At least 40 points are needed to go on.",
        "4. Second part: catalogue three books in 60 minutes, with the description and a class number. At least 10 points of 20.",
        "5. Merits, at most 8 points: work in a library 0.10 a month, up to 5; courses on libraries, archives or conservation 0.10 for each 10 hours, up to 2; languages up to 1.",
        "6. Celga 4 or its equal is needed. The certificate, or an official duplicate, is handed in by those who pass the first part, within ten days.",
        "7. The first part takes place on 17 October 2026 at 10:00 in the Faculty of Economics. The day may be moved by a notice in the gazette.",
        "8. Bring the identity card and a black pen. Telephones are switched off and put in the envelope that is handed out. Water is allowed.",
        "9. The list of who may sit the test is published in June. Mistakes in it can be reported within ten days.",
        "10. At equal points the better test decides, then the better second part, then a draw of lots.",
        "11. Whoever comes late to the first part is not let in. There is no second day, whatever the reason; for a birth or an operation the board decides.",
        "12. The provisional answers are published within three days. Whoever thinks one is wrong writes to the board within five days, with the article or the page.",
        "13. Those who get a post choose the place by their number on the list: two in Lugo, one each in Monforte, Viveiro, Sarria and Vilalba. The others go on "
        "a list for replacements that lasts four years.",
        "14. The board: a president, a secretary and three members, at least two of them librarians. Their names are published with the list of who may sit the test.",
        "",
        "How the second part is marked",
        "The areas in the right order 4, the signs between them 4, headings 4, the class number 5, neat and complete 3. Reference books lie on a table and may be used.",
        "",
        "Topics, with the pages of the reader that the province sells",
        "No | Topic | Part | Pages | Revised | Study from",
        *rows,
        "",
        "A quarter of the questions is taken from the common part and three quarters from the special part. Laws are asked as they stand on the day of this call.",
    ])


def academies():
    rng = random.Random(702)

    def row(r):
        days, hour = r.choice([("Mon Wed", "17:00"), ("Tue Thu", "19:30"), ("Sat", "10:00"), ("Fri", "17:00"), ("Mon Wed", "20:00")])
        what = r.choice(["town clerks", "nursing", "teachers", "police", "archives", "post office", "caretakers", "tax office", "libraries"])
        price = r.randint(78, 160) if what != "libraries" else r.randint(118, 165)
        return (f"{r.choice(['Academia Miño', 'Centro Rúa Nova', 'Opobur', 'Aula Dez', 'Academia Ancares', 'Lembrar'])} | {what} | {days} | {hour} | {price} | "
                f"{r.choice([0, 30, 45, 60])} | {r.choice(['Lugo', 'Lugo', 'Monforte', 'online'])} | {r.randint(5, 24)}")

    save("academies", fill(rng, [
        "Academies that prepare for public posts",
        "In euros a month. Entrance is paid once. Places in a group as each academy states them.",
        "",
        "Ask three things before you sign: how many of last time's group passed, whether the notes belong to you afterwards, and whether you can leave "
        "from one month to the next. An academy that promises a post is lying.",
        "",
        "Academy | For | Days | At | A month | Entrance | Where | Places",
    ], ["Academia Miño | libraries | Tue Thu | 17:00 | 95 | 30 | Monforte | 12"], row, 5600),
        "https://www.opolugo.example/academias", "Academies")


def oldexams():
    rng = random.Random(703)
    counts = {}
    for topic in range(1, 39):
        if topic == 31:
            counts[topic] = [0, 1, 0]
        elif topic == 36:
            counts[topic] = [1, 0, 0]
        elif topic in (4, 19, 22):
            counts[topic] = [rng.randint(5, 6) for _ in range(3)]
        else:
            counts[topic] = [rng.randint(1, 3) for _ in range(3)]
    small = sorted(counts, key=lambda topic: sum(counts[topic]))[:2]
    assert set(small) == {31, 36}
    for topic in counts:
        assert topic in (31, 36) or sum(counts[topic]) >= 3
    rows = [f"{topic} | {a} | {b} | {c} | {a + b + c} | {rng.randint(31, 88)}% | {rng.choice(['dates', 'definitions', 'articles of a law', 'order of steps', 'names', 'which is not true'])}"
            for topic, (a, b, c) in counts.items()]
    cut = [f"{year} | {part} | {rng.randint(180, 420)} | {rng.randint(40, 130)} | {rng.uniform(40, 48):.2f} | {rng.uniform(55, 68):.2f}"
           for year in range(2004, 2023, 3) for part in ("open", "disability")]
    remarks = [f"{rng.choice([2016, 2019, 2022])} | question {rng.randint(1, 80)} | {rng.choice(['struck out, two answers right', 'answer corrected', 'complaint refused', 'struck out, not in the topics'])} | "
               f"topic {rng.choice([t for t in range(1, 39) if t not in (31, 36)])}" for _ in range(50)]
    save("oldexams", [
        "Library assistants: what was asked in 2016, 2019 and 2022",
        "Counted by former candidates from the published tests. Right is the share of all candidates who answered well.",
        "",
        "Topic | 2016 | 2019 | 2022 | Together | Right | Mostly asks for",
        *rows,
        "",
        "Year | Places | Came | Passed the test | Lowest of the passed | Lowest with a post",
        *cut,
        "",
        "Questions that were disputed",
        "Year | Question | What came of it | Topic",
        *remarks,
    ], "https://www.opolugo.example/bibliotecas/exames", "What was asked")


def udc():
    rng = random.Random(704)
    main = [("0", "Generalities"), ("004", "Computers"), ("02", "Libraries"), ("1", "Philosophy"), ("159.9", "Psychology"), ("2", "Religion"), ("3", "Social sciences"),
            ("32", "Politics"), ("33", "Economics"), ("34", "Law"), ("37", "Education"), ("39", "Customs, folklore"), ("5", "Science"), ("51", "Mathematics"), ("52", "Astronomy"),
            ("53", "Physics"), ("54", "Chemistry"), ("55", "Geology"), ("58", "Plants"), ("59", "Animals"), ("61", "Medicine"), ("62", "Engineering"), ("63", "Farming"),
            ("64", "The household"), ("641.5", "Cooking"), ("7", "The arts"), ("72", "Architecture"), ("75", "Painting"), ("77", "Photography"), ("78", "Music"),
            ("79", "Games and sport"), ("8", "Language, literature"), ("9", "Geography, history"), ("91", "Geography"), ("929", "Lives of people"), ("94", "History")]
    places = [("(460)", "Spain"), ("(461.1)", "Galicia"), ("(469)", "Portugal"), ("(44)", "France"), ("(45)", "Italy"), ("(410)", "Great Britain")]
    forms = [("(03)", "dictionaries"), ("(075)", "schoolbooks"), ("(091)", "history of it"), ("(05)", "journals"), ("(084)", "pictures"), ("(038)", "word lists")]
    times = [('"17"', "18th century"), ('"18"', "19th century"), ('"19"', "20th century"), ('"20"', "21st century")]
    rows = [f"{code} | {name} | main table | shelf {rng.randint(1, 40)}" for code, name in main]
    while sum(len(line) + 1 for line in rows) < 5500:
        code, name = rng.choice(main)
        tail, word = rng.choice([*places, *forms, *times])
        line = f"{code}{tail} | {name}, {word} | put together | shelf {rng.randint(1, 40)}"
        if all(not other.startswith(f"{code}{tail} ") for other in rows):
            rows.append(line)
    save("udc", [
        "The Universal Decimal Classification, short",
        "For practice. The library's own table is longer.",
        "",
        "- The first figure is the great class. Each further figure divides it. After three figures there is a point, for the eye alone.",
        "- 4 is empty: languages stand with literature in 8.",
        "- Round brackets with a figure from 4 to 9 are a place, with a 0 a form. Quotes are a time, an equals sign a language.",
        "- A colon joins two subjects that belong together, a plus sign two that merely stand side by side.",
        "- On the shelf the general comes before the special: 7, then 7(03), then 72, then 72(460).",
        "- In Galician literature the number is 821.134.4 with a dash for the kind: -1 poems, -2 plays, -3 novels.",
        "",
        "Number | Subject | Made | Shelf",
        *rows,
    ], "https://www.clasificar.example/cdu", "The UDC, short")


def loans():
    rng = random.Random(705)
    kinds = ["novel", "children's book", "comic", "film", "music record", "journal", "travel guide", "dictionary", "e-reader", "map", "language course", "board game", "large print", "audiobook"]
    who = ["child card", "youth card", "adult card", "reading club", "school", "other library", "home service", "visitor card"]
    rows = []
    for kind in kinds:
        for card in who:
            days = rng.choice([7, 10, 14, 21, 28])
            rows.append(f"{kind} | {card} | {rng.choice([1, 2, 3, 5, 6, 10])} | {days} | {rng.choice([0, 1, 1, 2])} | {rng.choice(['yes', 'yes', 'no'])} | {rng.choice([1, 1, 2])} a day")
    save("loans", [
        "Rules for lending, provincial library",
        "In force since 1 January. Asked in the test in the wording of this paper.",
        "",
        "Art. 1. The card is free and valid for five years. Children get one with a signature of a parent.",
        "Art. 2. Not lent: what is older than 1958, what is unique, the reference shelves, and the local collection.",
        "Art. 3. A loan is made longer once or twice, as long as nobody else is waiting for it.",
        "Art. 4. Whoever brings a thing back late is blocked for as many days as the last column says, for each thing and each day, at most 90.",
        "Art. 5. What is lost or spoilt is replaced by the same edition, or by one the library names.",
        "Art. 6. A thing that is waited for is kept at the desk for three days.",
        "",
        "Thing | Card | At once | Days | Made longer | Can be reserved | Blocked for late",
        *rows[:108],
    ])


# n08, panels on the roof

def meter():
    rng = random.Random(801)
    rows, totals = [], [0] * 6
    day = datetime.date(2025, 6, 2)
    for week in range(52):
        cold = 1 + 0.55 * max(0, 1 - abs((week + 24) % 52 - 0 if (week + 24) % 52 < 26 else 52 - (week + 24) % 52) / 14)
        parts = [rng.uniform(42, 50) * (0.9 + 0.1 * cold), rng.uniform(8, 12) * cold, rng.uniform(10, 14) * cold, rng.uniform(13, 18) * cold, rng.uniform(9, 13) * cold, rng.uniform(24, 31) * cold]
        parts = [round(part, 1) for part in parts]
        totals = [a + b for a, b in zip(totals, parts)]
        rows.append(f"{day:%d/%m/%y} | " + " | ".join(f"{part:.1f}" for part in parts) + f" | {sum(parts):.1f} | {rng.uniform(2.9, 6.4):.1f} | {rng.choice(['Mon', 'Tue', 'Thu', 'Sat', 'Sun'])} {rng.choice(['07', '19', '20', '23'])} h | {rng.randint(-4, 8) if 20 <= week <= 42 else rng.randint(8, 31)} | {rng.randint(9, 38) if 20 <= week <= 42 else rng.randint(30, 78)} | {rng.choice([0, 0, 0, 1])}")
        day += datetime.timedelta(days=7)
    total = sum(totals)
    save("meter", [
        "Consumption by week and by hours of the day, in kWh",
        "Taken from the meter's portal. One year, 52 weeks. Hours are clock hours. Peak is the highest power of the week in kW.",
        "",
        "Contract: 9 kVA, one price at all hours. The water heater of 200 litres is switched on by its own clock at 23:00 and draws 2.4 kW. "
        "Degrees and hours of sun are those of the weather station at the airfield. A cut is an interruption of more than three minutes. What is missing for a day "
        "because the meter did not report is estimated from the day before and the day after.",
        "",
        "Week from | 22-6 h | 6-9 h | 9-12 h | 12-15 h | 15-18 h | 18-22 h | Week | Peak kW | Peak on | Degrees | Hours of sun | Cuts",
        *rows,
        "",
        "Year | " + " | ".join(f"{part:.0f}" for part in totals) + f" | {total:.0f}",
    ])
    print("meter: year", round(total), "from 9 to 18 h", round(sum(totals[2:5]) / total * 100), "% night", round(totals[0] / total * 100), "%")


def offers():
    rng = random.Random(802)
    firms = {
        "Soleval": (12600, "one for two panels", 2009), "Hélioz": (9700, "one string inverter for the whole roof", 2024),
        "Toits du Midi": (10800, "a micro-inverter under each panel", 2011)}
    items = ["panels, 12 of 500 W", "inverter", "rails and hooks", "cables and tubes", "box with fuses", "scaffolding", "work, two days", "papers for the grid", "tiles that break, allowance",
             "earthing", "app and gateway", "transport", "waste", "roof membrane", "first visit after a year", "drawing for the town hall", "snow guard", "bird mesh round the edge"]
    lines = []
    for firm, (total, inverter, since) in firms.items():
        shares = [rng.uniform(0.5, 1.5) * weight for weight in (30, 16, 7, 4, 4, 8, 17, 3, 1, 1.5, 1.5, 2, 1, 2, 1, 1, 1, 1.5)]
        scale = total / sum(shares)
        prices = [round(share * scale / 5) * 5 for share in shares]
        prices[0] += total - sum(prices)
        lines += ["", f"OFFER {firm}", f"In business since {since}. Power 6 kW, 12 panels. Inverter: {inverter}.",
                  f"Guarantee: panels 25 years, inverter {10 if firm == 'Hélioz' else 20 if firm == 'Soleval' else 25} years, work 10 years.",
                  f"Expected: {rng.randrange(7100, 7700, 50):,} kWh a year, counted {'without looking at shade' if firm == 'Hélioz' else 'with the shade of the afternoon'}.",
                  "Position | Unit | Amount | Euros with VAT | Remark"]
        for item, price in zip(items, prices):
            lines.append(f"{item} | {rng.choice(['piece', 'set', 'flat rate'])} | {12 if item.startswith('panels') else 1} | {price:,} | "
                         f"{rng.choice(['included', 'by our own people', 'as measured on the visit', 'prices held for 60 days', 'included'])}" if not item.startswith("panels") else
                         f"{item} | piece | 12 | {price:,} | silver frame")
        lines.append(f"Total {firm}: {total:,}")
        lines.append({"Soleval": "Payment: 40 percent on signing, 50 when the scaffolding stands, 10 at the end. Waiting time ten weeks. The rubbish stays with us for a week in a container on the street.",
                      "Hélioz": "Payment: half on signing, half on the last day. Waiting time two weeks. The work is done by a firm they hire for it, whose name they could not tell us yet.",
                      "Toits du Midi": "Payment: 30 percent on signing, the rest after the inspector. Waiting time as the town hall allows. Two of their own people, the same ones on both days."}[firm])
    save("offers", [
        "Three offers for the south-west side, typed off from the papers",
        "All three came to look at the roof. None wants money before the town hall has said yes.",
        *lines,
        "",
        "What each of them said on the roof: Soleval would take the gutter down for the scaffolding and put it back. Hélioz was here for ten minutes and did not go up. "
        "Toits du Midi counted the broken tiles, there are nine, and wants two spare rows for the edge.",
        "",
        "On top, if wanted: a battery of 5 kWh for 4,200, from Toits du Midi, guaranteed for 10 years.",
    ])


def aid():
    rng = random.Random(803)

    def row(r):
        return (f"{r.choice(['Q1', 'Q2', 'Q3', 'Q4'])} {r.randint(2019, 2026)} | {r.choice(['up to 3 kW', '3 to 9 kW', '9 to 36 kW', '36 to 100 kW'])} | {r.randint(60, 390)} | "
                f"{r.uniform(4, 13):.2f} | {r.uniform(9, 21):.2f} | {r.choice([12, 14, 16, 20])} | {r.randint(900, 14800):,}")

    save("aid", fill(rng, [
        "Panels on the roof: what the state adds",
        "For private houses that use their own power and sell what is left over.",
        "",
        "- The premium is paid once, by kW, after the first year of the contract. For 3 to 9 kW it is 80 euros a kW this quarter.",
        "- What you do not use is bought for 20 years at a fixed price.",
        "- Both are given only when the work is done by a firm with the quality mark for panels. Its certificate is asked for with the file, and is valid for a year.",
        "- The town hall has to agree before the work begins: one month, two when a listed building is within sight or within 500 metres.",
        "- After the work an inspector's certificate is needed, then the grid opens the meter for what goes out.",
        "- The contract to sell is only paid once the grid has your bank details and the signed contract. Whoever sends them later than three months after the start loses those months.",
        "- Nobody from the state rings at your door. Whoever says so is selling something.",
        "",
        "What was paid, quarter by quarter",
        "Quarter | Size | Premium a kW | Cents for what is left over | Cents for all | Years | Files",
    ], [], row, 5700),
        "https://www.toitsolaire.example/aides", "What the state adds")


def production():
    rng = random.Random(804)
    rows, made, used_own = [], 0, 0
    day = datetime.date(2026, 10, 3)
    for n in range(39):
        sky = rng.choice(["sun", "sun", "cloud", "rain", "fog until noon", "sun and cloud"])
        for part, share in (("until 12", 0.38), ("after 12", 0.62)):
            top = (22 - n * 0.22) * {"sun": 1, "cloud": 0.35, "rain": 0.18, "fog until noon": 0.6, "sun and cloud": 0.7}[sky]
            if sky == "fog until noon":
                share = 0.12 if part == "until 12" else 0.88
            kwh = top * share * rng.uniform(0.93, 1.05)
            house = rng.uniform(3, 8)
            own = min(kwh * 0.92, house)
            made, used_own = made + kwh, used_own + own
            rows.append(f"{day:%d/%m} | {part} | {sky} | {kwh:.1f} | {own:.1f} | {kwh - own:.1f} | {house - own:.1f} | {kwh / 2.1 * rng.uniform(0.9, 1.1):.1f} | {rng.randint(228, 243)} V | {rng.choice([12, 12, 12, 12])} of 12")
        day += datetime.timedelta(days=1)
    save("production", [
        "What the roof made, by morning and afternoon, in kWh",
        "Exported from the app. Own is what the house used at that moment, out what went to the grid, in what the house still took from it.",
        "",
        "Day | Part | Sky | Made | Own | Out | In | Best kW | Grid | Panels seen",
        *rows,
        "",
        f"Together: made {made:.0f}, used at home {used_own:.0f}, sent out {made - used_own:.0f}",
    ])
    print("production: made", round(made), "own", round(used_own), round(used_own / made * 100), "%")


def tariffs():
    rng = random.Random(805)

    def row(r):
        kind = r.choice(["one price", "night and day", "three colours", "weekend", "by the hour"])
        base = r.uniform(17.5, 23.5)
        cheap = base if kind == "one price" else base * r.uniform(0.62, 0.85)
        return (f"{r.choice(['Volta Rhône', 'Kilowatt Clair', 'Énergie du Ventoux', 'Plein Jour', 'Comptoir Vert', 'Lumen Sud', 'Élan'])} | {kind} | {r.choice([6, 9, 9, 12])} kVA | "
                f"{r.uniform(12, 21):.2f} | {base:.2f} | {cheap:.2f} | {r.choice(['23-7 h', '22-6 h', '12-14 h and 1-7 h', '13-17 h', 'all day Sat Sun']) if kind != 'one price' else '-'} | "
                f"{r.choice([0, 12, 24])} | {r.choice(['yes', 'no'])}")

    save("tariffs", fill(rng, [
        "Electricity prices for houses, November 2026",
        "The standing charge in euros a month, the rest in cents a kWh with all taxes.",
        "",
        "For a house with panels the cheap hours count when the sun is away: what you take in summer between ten and five is little. A price that is low at "
        "noon helps a house without panels more than one with them. Prices by the hour can be negative in spring and very high on a winter evening. You can "
        "go from one supplier to another at any time and at no cost, and the meter stays the same. The contract for what you sell goes on untouched.",
        "",
        "Supplier | Kind | Power | Standing | Price | Cheap hours | When | Bound for months | Green",
    ], ["Énergie du Ventoux | night and day | 9 kVA | 14.10 | 20.40 | 14.20 | 23-7 h | 0 | yes"], row, 6500),
        "https://www.prixdukwh.example/maisons", "Electricity prices for houses")


for write in (ply, paint, trailer, rigging, lakewind, leaflet, loan, meds, bus, exercises, repertoire, copying, licence, risers, warmups, chapters, tides, procedure,
              almanac, style, platforms, couriers, lab, packaging, kilnlog, lastdays, attendance, rules, vans, matchplan, drills, call, academies, oldexams, udc, loans,
              meter, offers, aid, production, tariffs):
    write()

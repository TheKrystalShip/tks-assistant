"""Writes results/: the long pages, logs and papers the invented conversations read. Everything is made up from fixed seeds, so the
files come out the same every time; they are kept beside the conversations and this script only says where they came from.

    python3 -I results.py
"""
import pathlib
import random

OUT = pathlib.Path(__file__).resolve().parent / "results"
LONGEST = 8000
# Shorter where a conversation would otherwise pass what one request may hold.
SHORTER = {"trays": 4500, "tiles": 4500, "fans": 4500, "zones": 4000, "flights": 5000, "smart": 4000, "drives": 4000, "plans": 3500, "ups": 2500, "memory": 4000, "rebuild": 6500, "kernel": 7000,
           "packages": 5000, "hashes": 5000, "organisers": 5000, "runlog": 5500, "jobs": 5000, "courses": 4500, "trial": 4000, "pension": 4000, "buses": 6500,
           "cars": 5000, "seats": 4000, "parking": 3000, "papers": 4000, "service": 5500, "tyres": 6500}


def table(head, rows):
    return "\n".join([" | ".join(head)] + [" | ".join(str(c) for c in row) for row in rows])


def page(url, title, text):
    return f'<fetched_page url="{url}" title="{title}">\n{text}\n</fetched_page>'


def write(name, text, wrap=None):
    longest = SHORTER.get(name, LONGEST)
    if len(text) > longest:
        text = text[:longest].rsplit("\n", 1)[0]
    (OUT / f"{name}.txt").write_text((page(*wrap, text) if wrap else text) + "\n")


def rows(seed, count, make):
    r = random.Random(seed)
    return [make(r, i) for i in range(count)]


WORDS = ("Alba Brisa Cala Dama Estel Faro Gavina Horta Illa Jonc Lluna Marina Neu Onada Pinya Roca Sorra Taronja Vela Xaloc").split()


def bathroom():
    sizes = ["70 x 90", "70 x 100", "70 x 120", "80 x 80", "80 x 100", "80 x 120", "90 x 90"]
    first = [["Lisa", "70 x 100", "white", "with a lip", "resin", "139.00", "in stock"], ["Pedra", "70 x 100", "sand", "extra-flat", "resin", "312.00", "3 weeks"]]
    trays = first + rows(11, 150, lambda r, i: [
        r.choice(WORDS), r.choice(sizes), r.choice(["white", "grey", "sand", "black"]), r.choice(["with a lip", "extra-flat"]),
        r.choice(["resin", "acrylic", "ceramic"]), f"{r.randrange(148, 305)}.{r.choice(['00', '50', '90'])}", r.choice(["in stock", "1 week", "2 weeks", "to order"])])
    write("trays", "Shower trays\nPrices in euros with VAT, collected at the shop. Delivery in the province 35 euros. A tray returned in its box within 30 days is refunded.\n\n"
          + table(["Line", "Size cm", "Colour", "Edge", "Material", "Price", "Delivery"], trays), ("https://www.banysgirones.example/trays", "Shower trays"))
    tiles = [["Duna", "sand", "20 x 20", "matt", "R10", "24.50", "1.00"]] + rows(12, 160, lambda r, i: [
        r.choice(WORDS), r.choice(["ivory", "sky", "moss", "clay", "graphite", "rose", "bone"]), r.choice(["10 x 10", "20 x 20", "7.5 x 30", "30 x 60"]),
        r.choice(["matt", "gloss", "satin"]), r.choice(["R9", "R10", "R11"]), f"{r.randrange(14, 39)}.{r.choice(['00', '20', '50', '90'])}", f"{r.choice([0.8, 1.0, 1.2, 1.44]):.2f}"])
    write("tiles", "Wall and floor tiles\nPrice in euros a square metre with VAT. Sold by the whole box. R is the class for slipping when wet.\n\n"
          + table(["Series", "Colour", "Size cm", "Finish", "Slip", "Price", "m2 a box"], tiles), ("https://www.banysgirones.example/tiles", "Tiles"))
    kinds = ["acrylic enamel", "paint for humid rooms", "plastic paint, washable", "silicate", "lime paint", "epoxy, two parts", "primer"]
    write("paints", "Paint for rooms with steam\nCover is for one coat on a smooth, primed wall. Classes of wet scrubbing run from 1, the hardest, to 5.\n\n"
          + table(["Product", "Kind", "Finish", "Cover m2 a litre", "Scrub class", "Dry after h", "Next coat h", "Tin l", "Price"], rows(13, 130, lambda r, i: [
              f"Nord {r.choice(WORDS)} {r.randrange(300, 990)}", r.choice(kinds), r.choice(["matt", "satin", "gloss"]), r.randrange(8, 14), r.randrange(1, 5),
              r.randrange(1, 7), r.randrange(4, 25), r.choice([0.75, 2.5, 4, 10]), f"{r.randrange(12, 96)}.{r.randrange(10, 99)}"])), ("https://www.pintures-nord.example/guide/humid-rooms", "Paint for humid rooms"))
    write("screens", "Shower screens\nTempered glass, coated on the inner side. Heights 195 and 200 cm. The profile takes up 15 mm.\n\n"
          + table(["Model", "Type", "For a tray of", "Glass mm", "Profile", "Bar", "Height", "Price"], rows(14, 125, lambda r, i: [
              r.choice(WORDS), r.choice(["fixed panel", "sliding", "hinged", "folding"]), r.choice(["90", "100", "110", "120"]), r.choice([5, 6, 8]),
              r.choice(["chrome", "black", "white", "brushed steel"]), r.choice(["to the wall", "to the ceiling", "none"]), r.choice([195, 200]), f"{r.choice([p for p in range(119, 540) if p not in (178, 236)])}.00"])),
          ("https://www.banysgirones.example/screens", "Shower screens"))


def lisbon():
    def flight(r, i):
        hour, minute = 6 + (i % 90) * 16 // 90, r.randrange(0, 12) * 5
        price = r.randrange(52, 78) if hour < 7 or hour > 20 else r.randrange(104, 168)
        return [f"{r.choice(['VO', 'TA', 'IB', 'AR'])}{r.randrange(1000, 9999)}", f"{r.choice(['Fri 9', 'Sat 10', 'Sun 11'])} Oct", f"{hour:02}:{minute:02}", f"{(hour + 1) % 24:02}:{minute:02}",
                r.choice(["direct", "direct", "via Madrid"]), r.choice(["cabin bag", "small bag only", "23 kg"]), price, r.randrange(1, 10)]
    write("flights", "Barcelona to Lisbon and back, 9 to 12 October\nTimes are local. Lisbon is one hour behind. Prices in euros for one adult, one way.\n\n"
          + table(["Flight", "Day", "Leaves", "Lands", "Stops", "Bag", "Price", "Seats left"], rows(21, 105, flight))
          + "\n\n" + table(["Flight", "Day", "Leaves", "Lands", "Stops", "Price"], rows(22, 40, lambda r, i: [f"VO{r.randrange(1000, 9999)}", "Mon 12 Oct", f"{7 + i // 3:02}:{r.randrange(0, 12) * 5:02}", "", "direct", r.randrange(188, 266)])),
          ("https://www.vols.example/bcn-lis?from=2026-10-09", "Barcelona to Lisbon"))
    trains = [[f"{h:02}:{m:02}", f"{h + (m + 40) // 60:02}:{(m + 40) % 60:02}", 18000 + h * 60 + m, r] for h in range(6, 24) for m, r in ((1, "daily"), (21, "daily"), (41, "not on Sunday"))]
    write("sintra", "Rossio to Sintra\nA train every 20 minutes or so, 40 minutes on the way. A single ticket is 2.45 euros on a rechargeable card that costs 0.50.\n\n"
          + table(["Leaves Rossio", "Arrives Sintra", "Train", "Runs"], trains) + "\n\nBack\n" + table(["Leaves Sintra", "Arrives Rossio", "Train", "Runs"], [[a, b, n + 1, r] for a, b, n, r in trains]),
          ("https://www.comboios.example/rossio-sintra", "Rossio to Sintra"))
    write("weather", "Lisbon in October, day by day\nThe station is at the airport. Rain in millimetres.\n\n" + table(["Year", "Day", "High", "Low", "Rain", "Wind km/h", "Sun h"], [
        [year, f"{day} Oct", r.randrange(19, 26), r.randrange(12, 18), r.choice([0, 0, 0, 0.4, 2.2, 8.6, 14]), r.randrange(6, 38), r.randrange(1, 11)]
        for year in range(2014, 2026) for r in [random.Random(year)] for day in range(8, 27)]), ("https://www.tempo.example/lisboa/october", "Lisbon in October"))
    places = ["the river station", "the arcades of the great square", "the market hall", "the fish wharf", "the tile workshop", "the old customs house", "the garden with the dragon tree", "the ferry pier", "the chapel of the sailors", "the electricity museum"]
    write("walks", "Flat walks in Lisbon\nEvery walk here climbs less than 20 metres in all.\n\n" + "\n\n".join(
        f"Walk {i + 1}. From {a} to {b}, {k / 10} km, {int(k * 1.6)} minutes without stops. The paving is {p}. There is a bench every {s} metres and a toilet at {c}. "
        f"Best {w}. Tram {t} brings you back from the end; the last one leaves at {h}:{m:02}."
        for i, (a, b, k, p, s, c, w, t, h, m) in enumerate(rows(23, 26, lambda r, i: [*r.sample(places, 2), r.randrange(8, 42), r.choice(["smooth", "small cobbles", "wooden boards", "asphalt"]),
            r.randrange(80, 400, 20), r.choice(places), r.choice(["before ten", "in the late afternoon", "on a weekday", "after rain, when the river smells of salt"]), r.choice([15, 18, 25, 28]), r.randrange(21, 24), r.randrange(0, 60, 5)]))),
        ("https://www.lisboanotes.example/walks/flat", "Flat walks"))


def server():
    names = ["Raw_Read_Error_Rate", "Spin_Up_Time", "Start_Stop_Count", "Reallocated_Sector_Ct", "Seek_Error_Rate", "Power_On_Hours", "Spin_Retry_Count", "Calibration_Retry_Count",
             "Power_Cycle_Count", "Power-Off_Retract_Count", "Load_Cycle_Count", "Temperature_Celsius", "Reallocated_Event_Count", "Current_Pending_Sector", "Offline_Uncorrectable", "UDMA_CRC_Error_Count", "Multi_Zone_Error_Rate"]
    raw = {"Reallocated_Sector_Ct": 24, "Current_Pending_Sector": 8, "Power_On_Hours": 58211, "Temperature_Celsius": 39, "Power_Cycle_Count": 61, "Load_Cycle_Count": 2213}
    write("smart", "smartctl 7.4 2023-08-01 r5530 [x86_64-linux] (local build)\n=== START OF INFORMATION SECTION ===\nModel Family:     Western Digital Red\nDevice Model:     WDC WD40EFRX-68N32N0\nUser Capacity:    4,000,787,030,016 bytes [4.00 TB]\n"
          "Rotation Rate:    5400 rpm\nSMART overall-health self-assessment test result: PASSED\n\nID# ATTRIBUTE_NAME          VALUE WORST THRESH TYPE      UPDATED  RAW_VALUE\n"
          + "\n".join(f"{i + 1:3} {n:<26} {200 - i:3}   {198 - i:3}   {0 if i % 3 else 51:3}    {'Pre-fail' if i % 3 == 0 else 'Old_age '}  Always   {raw.get(n, 0)}" for i, n in enumerate(names))
          + "\n\nSMART Self-test log\n" + "\n".join(f"#{i:2}  Short offline       Completed without error       00%     {58100 - i * 168}         -" for i in range(1, 21))
          + "\n\nError log, newest first\n" + "\n".join(f"Error {40 - i} occurred at disk power-on lifetime: {58190 - i * 7} hours\n  ER 40 41 {r.randrange(16, 250):02x} {r.randrange(16, 250):02x} {r.randrange(16, 250):02x} {r.randrange(16, 250):02x} 40  UNC at LBA = 0x{r.randrange(10**8, 7 * 10**9):09x}" for r in [random.Random(31)] for i in range(38)))
    models = [("Toshiba N300", "CMR"), ("WD Red Plus", "CMR"), ("Seagate IronWolf", "CMR"), ("WD Red", "SMR"), ("Seagate BarraCuda", "SMR"), ("WD Purple", "CMR"), ("Toshiba P300", "SMR"), ("Seagate Exos", "CMR")]

    def drive(r, i):
        (model, how), size = r.choice(models), r.choice([2, 3, 4, 4, 6, 8, 10, 12])
        price = r.randrange(104, 140) if size == 4 else size * r.randrange(24, 31) + 20
        return [model, f"{size} TB", how, r.choice([5400, 5640, 7200]), r.choice([64, 128, 256, 512]), r.choice([2, 3, 5]), r.choice([180, 300]), price, r.choice(["today", "2 days", "a week"])]
    write("drives", "Drives for a NAS\nPrices in euros with VAT. How a drive records is as its maker states it.\n\n" + table(["Model", "Size", "Records", "rpm", "Cache MB", "Warranty y", "TB a year", "Price", "Ships"], rows(32, 135, drive)),
          ("https://www.discosydatos.example/nas-drives", "Drives for a NAS"))
    write("plans", "Storage boxes\nReached by SFTP, rsync, borg and restic. Prices in euros a month without VAT.\n\n" + table(["Plan", "Room", "Snapshots", "Sub-accounts", "Connections", "Place", "Traffic", "A month"], rows(33, 100, lambda r, i: [
        f"BX{(i % 5) * 10 + 11}-{r.choice(['A', 'B', 'C'])}{i}", ["1 TB", "5 TB", "10 TB", "20 TB", "40 TB"][i % 5], [10, 20, 30, 40, 50][i % 5], 100, 10, r.choice(["Falkenstein", "Helsinki", "Nuremberg"]), "unlimited",
        f"{[3.2, 10.9, 20.8, 40.6, 80.2][i % 5] + r.randrange(0, 60) / 100:.2f}"])), ("https://www.almacenbox.example/plans", "Storage boxes"))
    r = random.Random(34)
    write("rebuild", "\n".join(f"Nov  6 {(16 * 60 + i * 5) // 60 % 24:02}:{(i * 5) % 60:02}:0{r.randrange(1, 9)} md0: [{'=' * (i // 6)}>{'.' * (20 - i // 6)}]  recovery = {i / 1.2:4.1f}% ({int(i / 120 * 3906886464)}/3906886464) finish={(120 - i) * 4.6:.1f}min speed={130000 - i * 280 + r.randrange(-900, 900)}K/sec" for i in range(110)))
    parts = ["r8169 0000:02:00.0 eno1: Link is Up - 1Gbps/Full - flow control rx/tx", "audit: type=1400 apparmor=\"ALLOWED\" operation=\"open\" profile=\"smbd\"", "systemd[1]: Starting Daily man-db regeneration...", "systemd[1]: Finished Rotate log files.",
             "CRON[{n}]: pam_unix(cron:session): session opened for user root(uid=0)", "smbd[{n}]: connection from 192.168.1.{m}", "EXT4-fs (md0): mounted filesystem with ordered data mode", "systemd-timesyncd[{n}]: Synchronized to time server 162.159.200.{m}:123",
             "sshd[{n}]: Accepted publickey for sam from 192.168.1.{m} port 5{n}", "e2scrub_all.service: Deactivated successfully."]
    write("kernel", "\n".join(f"Nov  6 {19 + i // 60}:{i % 60:02}:{r.randrange(10, 59)} tortuga " + r.choice(parts).format(n=r.randrange(1000, 9999), m=r.randrange(2, 250)) for i in range(120)))


def deposit():
    lines = {14: "The landlord may keep from the deposit the cost of repairs beyond the wear of ordinary use, against invoices.", 17: "At the end of the contract the tenant pays for the painting of the flat."}
    subjects = ["The tenant", "The landlord", "Either party", "The agency"]
    duties = ["tells the other in writing", "keeps the receipts", "allows a visit agreed two days before", "answers within ten days", "bears the cost of small repairs up to 75 euros", "may not sublet a room without leave in writing",
              "keeps the stairs and the yard free", "reports damp or a leak at once", "has the boiler looked over once a year", "keeps to the hours of rest of the building", "returns every key that was handed over", "may not drill into tiles without asking"]
    r = random.Random(41)
    write("contract", "LEASE OF A DWELLING\nIn Figueres. Flat of 74 square metres, third floor, unfurnished. Rent 850 euros a month, paid by the seventh. Deposit of two months.\n\n" + "\n\n".join(
        f"Clause {n}. " + lines.get(n, " ".join(f"{r.choice(subjects)} {r.choice(duties)}, {r.choice(['save in an emergency', 'unless both agree otherwise', 'as the law provides', 'during the whole of the contract', 'at the address given at the head of this contract'])}." for _ in range(4))) for n in range(1, 24)))
    write("tariffs", "Electricity tariffs compared\nEuros a kWh without tax; the power term in euros a kW and day. A flat of 74 m2 with 2,400 kWh a year.\n\n" + table(["Company", "Tariff", "Peak", "Flat hours", "Off-peak", "Power", "Tied for", "Green", "A year"], rows(42, 118, lambda r, i: [
        f"{r.choice(WORDS)} Energia", r.choice(["one price", "three periods", "night", "weekend", "indexed"]), f"{r.uniform(.14, .24):.3f}", f"{r.uniform(.11, .17):.3f}", f"{r.uniform(.07, .12):.3f}", f"{r.uniform(.08, .14):.3f}",
        r.choice(["no", "12 months"]), r.choice(["yes", "no"]), r.randrange(410, 720)])), ("https://www.compara-llum.example/tarifas", "Electricity tariffs"))
    towns = ["Agullana", "Avinyonet", "Borrassà", "Cabanes", "Castelló", "Fortià", "Garriguella", "Llers", "Navata", "Peralada", "Roses", "Vilabertran", "Vilafant"]
    write("water", "Change of holder of a water supply\nFor a flat with a contract in force. It is free when the supply was not cut.\n\nYou need: your identity document, the deed or the lease, a reading of the meter not older than three days, and the number of an account.\n\n"
          + "\n".join(f"{i + 1}. {s}" for i, s in enumerate(["Open the form with your certificate or a code sent to your telephone.", "Give the number of the supply. It stands on any bill of the last holder, at the top right.", "Write the reading, the black figures alone.", "Add the papers as one PDF of at most 10 MB.", "Sign. The change is made within five working days."]))
          + "\n\nTariff by town, euros\n" + table(["Town", "Block m3", "Water", "Sewer", "Regional levy", "Fixed, two months"], [[t, b, f"{r.uniform(.4, 2.4):.3f}", f"{r.uniform(.2, .7):.3f}", f"{r.uniform(.5, 1.3):.3f}", f"{r.uniform(9, 19):.2f}"] for t in towns for b in ("0-18", "18-30", "30-54", "over 54")])
          + "\n\nOffices\n" + "\n".join(f"{t}: {r.choice(['Monday', 'Tuesday', 'Thursday'])} 9:00-13:30, telephone 972 555 {r.randrange(100, 999)}" for t in towns), ("https://www.aigues-emporda.example/tramits/canvi-titular", "Change of holder"))


def stall():
    r = random.Random(51)
    rules = ["Every stall is set up by 9:30 and stays until 20:00 on both days.", "Open flames, gas bottles and candles are not allowed. Cooking is by electricity alone.", "Each stall has one socket of 2,300 watts. An adapter that shares it is taken away.",
             "Whoever prepares or serves food holds a certificate of food handling, or works under somebody who does and who is present.", "What holds one of the fourteen allergens is marked where the buyer sees it.", "Glass is not used. Cups and plates are of paper or are washed and used again.",
             "Cars leave the square by 9:15 and come back after 20:15.", "A stall sells what it named in its request and nothing else.", "Rubbish is taken to the containers behind the library, sorted.", "Music is the town's. A stall has none of its own.",
             "The deposit for the stall is 40 euros and is given back when the place is clean.", "In heavy wind the town may close the market; the stall's fee is then returned."]
    holders = ["School parents, stall 27", "Scouts", "Hospice friends", "Choir", "Football club", "Library friends", "Bee keepers", "Potters", "Knitters", "Mountain club", "Theatre group", "Animal shelter"]
    write("market-rules", "RULES OF THE CHRISTMAS MARKET\n12 and 13 December. Your stall: 27.\n\n" + "\n".join(f"{i + 1}. {rule}" for i, rule in enumerate(rules)) + "\n\nPlaces\n"
          + table(["Stall", "Who", "Row", "Size m", "Beside", "Request no."], [[n, "School parents" if n == 27 else r.choice(holders[1:]), "ABCDEF"[n // 12], "3 x 2" if n == 27 else r.choice(["2 x 2", "3 x 2", "3 x 3"]), r.choice(["the fountain", "the arcade", "the town hall", "the library", "the plane tree"]), f"NX-{r.randrange(1000, 9999)}"] for n in range(1, 72)])
          + "\n\nHours of the square\n" + "\n".join(f"{h}:00 to {h + 1}:00 - {r.choice(['the choir sings on the steps', 'the brass band', 'the puppet play', 'free', 'the tale teller', 'the lighting of the tree'])}, {r.choice(['Saturday', 'Sunday', 'both days'])}" for h in range(10, 20)))
    goods = ["paper cups 200 ml", "paper cups 250 ml", "apple juice 10 l", "apple juice 5 l", "napkins", "chocolate 1 kg", "milk 6 x 1 l", "cinnamon 500 g", "cloves 250 g", "wooden stirrers", "sugar 5 kg"]
    write("wholesalers", "Food wholesalers in the province of Girona\nThose marked public sell to anybody; the others ask for a tax number.\n\n" + table(["Name", "Town", "Sells to", "Has", "Smallest order", "Saturday"], [[f"{r.choice(WORDS)} {r.choice(['Majoristes', 'Distribucions', 'Alimentació', 'Cash'])}",
          r.choice(["Girona", "Salt", "Celrà", "Banyoles", "Olot", "Figueres", "Vic", "Cassà"]), r.choice(["public", "with a tax number"]), ", ".join(r.sample(goods, 3)), f"{r.choice([0, 0, 30, 50, 100])} euros", r.choice(["9-13", "closed", "8-14"])] for _ in range(76)]), ("https://www.majoristes.example/girona/food", "Food wholesalers"))
    steps = ["The association names a person who answers for the raffle.", "The notice is handed in ten working days before the first ticket is sold.", "It states how many tickets there are, what one costs, the prizes and their worth, and the day and place of the draw.",
             "The draw is public. A record of the numbers drawn is kept for a year.", "A prize nobody fetches within thirty days stays with the association.", "Money may not be a prize, nor may anything dangerous where children take part."]
    write("raffle", "Raffles and tombolas for a good cause\n\n" + "\n\n".join(f"{i + 1}. {s}" for i, s in enumerate(steps)) + "\n\nTax by the worth of the tickets sold\n" + table(["From euros", "To euros", "Rate", "Form", "Within"], [[i * 250, i * 250 + 250, "free" if i < 12 else f"{5 + i // 12} %", r.choice(["042", "043", "-"]), f"{r.choice([10, 20, 30])} days"] for i in range(40)])
          + "\n\nNotices handed in this year\n" + table(["No.", "Association", "Tickets", "Price", "Day"], [[1000 + i, r.choice(holders[1:]), r.randrange(100, 2000, 50), r.choice([1, 2, 3, 5]), f"{r.randrange(1, 29)}.{r.randrange(1, 13)}"] for i in range(95)]), ("https://www.ajuntament.example/tramits/rifes", "Raffles"))


def photos():
    r = random.Random(61)
    ways = ["md5", "sha1", "sha256", "blake3", "xxh3", "aHash", "dHash", "pHash", "wHash", "colour hash"]
    write("hashes", "Hashes compared\nThe first five are of the file's bytes, the others of what the picture looks like. Distance is in bits of 64.\n\n" + table(["Way", "Pictures", "Of", "Seconds", "MB a second", "Pairs found", "Wrong pairs", "Distance"], [[w, r.choice([1000, 5000, 20000]), r.choice(["the bytes", "a small copy"]) if i % 10 > 4 else "the bytes",
          r.randrange(3, 900), r.randrange(40, 3200), r.randrange(0, 800), 0 if i % 10 < 5 else r.randrange(0, 160), "-" if i % 10 < 5 else r.randrange(0, 12)] for i in range(150) for w in [ways[i % 10]]]), ("https://docs.fotohash.example/compare", "Hashes compared"))
    names = ["exifread", "Pillow", "piexif", "pyexiv2", "exif", "PyExifTool", "hachoir", "rawpy", "pillow-heif", "imageio"]
    does = ["reads the tags of JPEG and TIFF", "reads raw files of most makers", "a wrapper around a program that must be installed", "reads and writes tags in place", "opens HEIC files", "reads the length and codec of a video", "changes the time of many files at once", "draws a map from positions"]
    write("packages", "Packages that match exif\n\n" + "\n".join(f"{names[i] if i < 10 else r.choice(names).lower() + '-' + r.choice(WORDS).lower()} {r.randrange(0, 12)}.{r.randrange(0, 30)}.{r.randrange(0, 9)} - {r.choice(does)}. Python {r.choice(['3.8', '3.9', '3.10'])} or newer. Released {r.randrange(2018, 2027)}-{r.randrange(1, 13):02}-{r.randrange(1, 28):02}." for i in range(78)), ("https://pypi.example/search?q=exif", "Search: exif"))
    out, second = ["old,new,reason"], 0
    for i in range(125):
        second += r.randrange(1, 4000)
        stamp = f"2017-08-{5 + second // 86400:02}_{second // 3600 % 24:02}-{second // 60 % 60:02}-{second % 60:02}"
        out.append(f"Formentera 2017/DSC_{1200 + i:04}.JPG,2017/08/{stamp}.jpg,exif" if i % 9 else f"Formentera 2017/IMG-201708{5 + second // 86400:02}-WA{i:04}.jpg,2017/08/2017-08-{5 + second // 86400:02}_00-00-00.jpg,name")
    write("plan", "\n".join(out))
    write("runlog", "\n".join(f"[{i * 21 // 60:02}:{i * 21 % 60:02}] {r.choice(['read', 'read', 'read', 'linked'])} {r.randrange(120, 980)} files of {r.choice(['Canon', 'Nikon', 'iPhone', 'Moto'])}/{r.randrange(2009, 2026)}-{r.randrange(1, 13):02}"
          + (f"; warning: [minor] maker notes of {r.randrange(2, 40)} files not read whole" if i % 4 == 0 else "") for i in range(114)))


def dog():
    r = random.Random(71)
    parts = ["Before the first use shake the bottle for half a minute.", "Clean the ear with the cleaner your vet gave you, let the dog shake, and wipe away what comes out.", "Wait ten minutes. Then put the drops in without touching the ear with the tip.",
             "Rub the base of the ear for about thirty seconds, so that the drops reach the bottom.", "Do not use it when the ear drum is torn. Your vet looks for that first.", "Stop and call your vet if the dog tilts its head, walks unsteadily or seems to hear less.",
             "Keep below 25 degrees, in its box. Throw it away one month after it was opened.", "Wear gloves if your skin reacts easily. Wash your hands afterwards."]
    write("leaflet", "PACKAGE LEAFLET\nEar drops for dogs, suspension. For use in the ear alone.\n\n" + "\n\n".join(parts) + "\n\nHow much\n" + table(["Weight of the dog kg", "Drops in each ear", "Times a day", "Days"], [[f"{w} to {w + 2}", 2 + w // 5, 2, "as your vet says"] for w in range(1, 60, 2)])
          + "\n\nSeen in trials, for each thousand dogs\n" + table(["What was seen", "With the drops", "With a cleaner alone"], [[x, r.randrange(0, 30), r.randrange(0, 30)] for x in ["redness", "itching", "head shaking", "vomiting", "loose stool", "tired", "less appetite", "pain at the ear", "hearing less", "unsteady walk"]]))
    foods = ["rice, boiled", "potato, boiled", "carrot", "courgette", "apple", "egg white", "egg yolk", "chicken breast", "turkey", "beef, lean", "liver", "kidney", "sardine", "dried cod", "tuna", "fresh cheese", "hard cheese", "yoghurt", "milk", "bone meal", "pasta", "bread", "pumpkin", "pear", "green beans"]
    write("phosphorus", "Phosphorus in what people give their dogs\nMilligrams in 100 grams as eaten. Onion, garlic, grapes, raisins and chocolate are poisonous whatever stands here.\n\n" + table(["Food", "Sample", "Phosphorus", "Protein g", "Salt g", "kcal"], [[f, s, r.randrange(15, 60) if i < 6 or i > 20 else r.randrange(150, 760), r.randrange(0, 30), f"{r.uniform(0, 2.4):.2f}", r.randrange(14, 420)]
          for i, f in enumerate(foods) for s in ("raw", "cooked", "tinned", "dried", "frozen", "shop's own")]), ("https://www.gosinutricio.example/fosfor", "Phosphorus"))
    write("dogfood", "Dry foods for kidneys and for old dogs\nPhosphorus and protein in per cent of the dry matter.\n\n" + table(["Maker", "Food", "For", "Phosphorus", "Protein", "Fat", "kcal in 100 g", "Bag kg", "Price"], rows(72, 128, lambda r, i: [
        r.choice(WORDS), r.choice(["duck", "lamb", "fish", "turkey", "vegetable"]), (k := r.choice(["kidneys", "senior", "adult"])), f"{r.uniform(.2, .5) if k == 'kidneys' else r.uniform(.7, 1.3):.2f}", r.randrange(12, 32), r.randrange(8, 21), r.randrange(330, 420), r.choice([2, 4, 7, 12]), f"{r.randrange(14, 92)}.90"])),
          ("https://www.gosinutricio.example/comparativa-renal", "Foods compared"))


def work():
    given = [["Colorants Ter", "Salt", "quality control", "29,500", "day", "permanent"], ["Biolàctia", "Vic", "microbiology", "32,000", "shifts", "permanent"], ["University, research group", "Girona", "laboratory technician", "27,800", "day", "2 years"]]
    listed = rows(81, 120, lambda r, i: [f"{r.choice(WORDS)} {r.choice(['Labs', 'Química', 'Paper', 'Aigua', 'Farma'])}", r.choice(["Olot", "Celrà", "Blanes", "Vic", "Figueres", "Cassà", "Ripoll"]), r.choice(["sampling", "analysis", "production", "quality control", "stores"]),
              f"{r.randrange(21, 28)},{r.choice(['000', '400', '800'])}", r.choice(["day", "shifts", "nights"]), r.choice(["permanent", "6 months", "1 year"])])
    for at, row in zip((6, 17, 31), given):
        listed.insert(at, row)
    write("jobs", "Laboratory technicians, province of Girona and around\nPay in euros a year before tax, as the advert states it.\n\n" + table(["Company", "Place", "Work", "Pay", "Hours", "Contract"], listed), ("https://www.feina-lab.example/girona?role=technician", "Laboratory technicians"))
    r = random.Random(83)
    write("cv", "CURRICULUM VITAE\n\nEDUCATION\n1999-2003 Secondary school\n2003-2005 Higher certificate, analysis and quality control\n\nWORK\n" + "\n".join(f"- {d}" for d in ["2005-2008 Paint shop: mixing colours, counter, stock", "2008-2017 Paper mill, laboratory: sampling every two hours, moisture, tear strength, whiteness, writing the shift's report",
          "2017- Printing ink maker, laboratory: viscosity, tack, grind, drying time, keeping the standards, ordering reagents"]) + "\n\nDUTIES\n" + "\n".join(f"- {r.choice(['Measured', 'Recorded', 'Prepared', 'Checked', 'Ordered', 'Cleaned'])} {r.choice(['samples', 'standards', 'reagents', 'the balances', 'the rheometer', 'the fume hood', 'the archive'])} {r.choice(['daily', 'weekly', 'for each batch', 'on request', 'for the audit'])}" for _ in range(60))
          + "\n\nCOURSES\n- Hazardous materials licence\n- First aid\n- Spreadsheets, advanced\n\nOTHER\n- Can use the fax\n- Driving licence B\n- Choir, alto")
    stops = ["Station", "Plaça Catalunya", "Hospital", "Montilivi", "Salt centre", "Salt industrial park", "Fontajau", "Vista Alegre", "Pont Major"]
    write("buses", "City lines, winter timetable\nWorking days. Times at the first stop named, then minutes to the last.\n\n" + table(["Line", "From", "To", "Leaves", "Minutes", "Low floor", "Zone"], rows(84, 165, lambda r, i: [f"L{r.randrange(1, 12)}", *r.sample(stops, 2), f"{6 + i // 11:02}:{i * 5 % 60:02}", r.randrange(9, 34), r.choice(["yes", "no"]), r.choice([1, 1, 2])])), ("https://www.busostren.example/girona-lines", "City lines"))
    write("taxes", "What is left of a year's pay\nOne person, no other income. Euros. Twelve payments.\n\n" + table(["Pay a year", "Children", "Insurance", "Income tax", "Left a year", "Left a month"], [[f"{p:,}", c, f"{int(p * .065):,}", f"{(t := int((p - 12000) * .27) - c * 420):,}", f"{(n := p - int(p * .065) - t):,}", f"{n // 12:,}"] for p in range(20000, 42000, 500) for c in (0, 1, 2)]), ("https://www.renda-neta.example/taula", "Pay after tax"))


def car():
    given = [["Skoda Octavia estate", 2015, "1.4 TSI petrol", "132,000", "8,400", "Olot"], ["Seat Leon ST", 2014, "1.2 TSI petrol", "98,000", "8,900", "Girona"], ["Toyota Auris hybrid estate", 2014, "1.8 hybrid", "151,000", "8,950", "Banyoles"]]
    models = [("Peugeot 308 SW", "1.2 PureTech petrol"), ("Ford Focus estate", "1.0 petrol"), ("Opel Astra estate", "1.4 petrol"), ("Kia Ceed SW", "1.6 petrol"), ("Renault Megane estate", "1.5 diesel"), ("Hyundai i30 CW", "1.6 petrol"), ("VW Golf estate", "1.6 diesel"), ("Dacia Logan MCV", "0.9 petrol")]
    listed = rows(91, 110, lambda r, i: [*(m := r.choice(models))[:1], r.randrange(2011, 2018), m[1], f"{r.randrange(90, 210)},{r.randrange(0, 9)}00", f"{r.randrange(5, 9)},{r.randrange(1, 9)}00", r.choice(["Girona", "Salt", "Vic", "Figueres", "Blanes", "Ripoll"])])
    for at, row in zip((9, 22, 35), given):
        listed.insert(at, row)
    write("cars", "Estate cars up to 9,000 euros\n\n" + table(["Car", "Year", "Engine", "Kilometres", "Price", "Place"], listed), ("https://www.cotxesgirona.example/estates?max=9000", "Estate cars"))
    r = random.Random(93)
    jobs = ["oil and filter", "air filter", "cabin filter", "brake fluid", "spark plugs", "timing belt and water pump", "coolant", "gearbox oil", "brake pads", "auxiliary belt", "battery test", "wheel alignment"]
    write("service", "Service plan, 1.4 TSI of 2013 to 2017\nWhichever comes first, the distance or the time. Hours are the workshop's.\n\n" + table(["At km", "Job", "Or after", "Part", "Hours", "Torque Nm"], [[f"{k * 15:,},000".replace(",,", ","), j, f"{r.randrange(1, 9)} years", f"04E {r.randrange(100, 999)} {r.randrange(100, 999)} {r.choice('ABCDEF')}", f"{r.uniform(.2, 4):.1f}", r.choice([9, 20, 25, 30, 50, 110])]
          for k in range(1, 13) for j in r.sample(jobs, 11)]), ("https://www.tallernotes.example/14tsi/plan", "Service plan"))
    write("tyres", "Tyres 205/55 R16, tested\nBraking in metres from 100 km/h dry, from 80 wet, from 50 on snow. Marks from 1, the best, to 5.\n\n" + table(["Tyre", "Kind", "Dry", "Wet", "Snow", "Noise dB", "Wear km", "Mark", "Price"], rows(94, 122, lambda r, i: [
        f"{r.choice(WORDS)} {r.choice(['Sport', 'Eco', 'All', 'Alpin', 'Tour'])} {r.randrange(1, 9)}", (k := r.choice(["summer", "all-season", "winter"])), f"{r.uniform(35, 44):.1f}", f"{r.uniform(28, 36):.1f}", "-" if k == "summer" else f"{r.uniform(24, 32):.1f}", r.randrange(67, 74), f"{r.randrange(28, 62)},000", f"{r.uniform(1.6, 4):.1f}", r.randrange(58, 131)])),
          ("https://www.pneumatics.example/test/205-55-16", "Tyres tested"))


def sundry():
    write("feeders", "Feeders for the garden and the window\nEuros with VAT.\n\n" + table(["Feeder", "For", "Holds g", "Tray", "Squirrel guard", "Price"], [["Finestra Plus", "window", 350, "comes out", "no", "31.00"]] + rows(101, 150, lambda r, i: [
        f"{r.choice(WORDS)} {r.randrange(1, 60)}", (k := r.choice(["window", "branch", "pole", "wall"])), r.randrange(100, 1800, 50), r.choice(["comes out", "fixed", "none"]), r.choice(["yes", "no"]), f"{r.randrange(14, 46) if k == 'window' else r.randrange(9, 90)}.{r.choice(['00', '50', '90'])}"])), ("https://www.ocellsijardi.example/feeders", "Feeders"))
    r = random.Random(102)
    birds = ["teal", "pintail", "shoveler", "crane", "flamingo", "marsh harrier", "kingfisher", "bearded tit", "snipe", "glossy ibis", "stork", "osprey", "black-winged stilt", "reed bunting", "bittern"]
    write("birds", "Places to watch birds\n\n" + "\n\n".join(f"{n}. {t}, {k} km from the car park, {h} hide{'s' if h != 1 else ''}, path of {p}. Seen in {m}: {', '.join(r.sample(birds, 4))}. {o}" for n, t, k, h, p, m, o in
          [[f"{r.choice(['Estany', 'Bassa', 'Riera', 'Aiguamolls', 'Serra', 'Cap'])} {r.choice(['de', 'del', 'd’en'])} {w}", r.choice(["marsh", "lake", "coast", "river wood", "hills"]), f"{r.uniform(.2, 5):.1f}", r.randrange(0, 8), r.choice(["earth", "boards", "gravel", "sand"]), r.choice(["November", "winter", "spring", "every month"]),
            r.choice(["Dogs on a lead.", "No dogs.", "Closed from March to June.", "A bus on Sundays.", "The gate is shut at dusk."])] for w in WORDS * 2]), ("https://www.ocellsijardi.example/observatoris", "Places to watch birds"))
    write("binoculars", "Binoculars\nEye relief matters to those who wear glasses: 15 mm or more.\n\n" + table(["Model", "Power", "Field m at 1000", "Near m", "Eye relief mm", "Weight g", "Tight against water", "Price"], rows(103, 128, lambda r, i: [
        f"{r.choice(WORDS)} {r.choice(['Nature', 'Trail', 'Pro', 'HD'])}", r.choice(["8 x 32", "8 x 42", "10 x 32", "10 x 42", "10 x 50", "12 x 50"]), r.randrange(92, 145), f"{r.uniform(1.5, 5):.1f}", r.randrange(11, 20), r.randrange(420, 980), r.choice(["yes", "no"]), r.randrange(89, 460)])), ("https://www.ocellsijardi.example/binoculars", "Binoculars"))


def second():
    """What the second stretch of each conversation reads."""
    r = random.Random(111)
    say = lambda parts, n: " ".join(r.choice(parts) for _ in range(n))
    wet = ["In zone 0, inside the tray, only 12 volts are allowed.", "In zone 1, over the tray up to 2.25 metres, a fitting has at least IPX4 and is fixed.", "In zone 2, up to 60 centimetres from the tray and over the basin, a fitting has at least IPX4.", "Outside the zones the rules of any room hold.",
           "A socket stands at least 60 centimetres from the edge of the tray.", "Every circuit of the room is behind a differential switch of 30 milliamperes.", "Metal pipes are joined to earth where they come into the room.", "A switch stands outside or is worked by a cord."]
    write("zones", "Electricity in rooms with a bath or a shower\n\n" + "\n".join(f"{i + 1}. {x}" for i, x in enumerate(wet)) + "\n\nWhat the figures of an IP class mean\n" + table(["Class", "Dust", "Water", "Where", "Example"], [[f"IP{a}{b}", ["none", "a hand", "a finger", "a tool", "a wire", "some dust", "no dust"][a], ["none", "drops", "drops at 15 degrees", "spray", "splashes", "jets", "strong jets", "a bath"][b],
          r.choice(["dry rooms", "zone 2", "zone 1", "outside"]), r.choice(["ceiling lamp", "mirror lamp", "spot", "strip", "wall lamp"])] for a in range(7) for b in range(8)]) + "\n\nLamps looked at this year\n" + table(["Lamp", "Class", "Watts", "Zone", "Kept its class"], [[f"{r.choice(WORDS)} {r.randrange(300, 990)}", r.choice(["IP20", "IP23", "IP44", "IP65"]), r.randrange(4, 30), r.choice([1, 2, 3]), r.choice(["yes", "yes", "no"])] for _ in range(70)]), ("https://www.reglament-bt.example/banys", "Rooms with a bath"))
    write("fans", "Fans for a bathroom\nThe air moved is measured free, without a duct.\n\n" + table(["Fan", "Duct mm", "m3 an hour", "dB", "Watts", "Runs on", "Humidity switch", "Price"], [["Silenzi 95", 100, 95, 25, 8, "yes", "no", "61.00"]] + [[f"{r.choice(WORDS)} {r.randrange(300, 990)}", r.choice([80, 100, 120, 125]), r.randrange(70, 190), r.randrange(19, 42), r.randrange(4, 25), r.choice(["yes", "no"]), r.choice(["yes", "no"]), f"{r.randrange(18, 96)}.{r.choice(['00', '50', '90'])}"] for _ in range(135)]), ("https://www.ventila.example/bany", "Fans"))
    write("airport", "From the airport into Lisbon\n\nThe metro is red line to Alameda and then green; a ticket is 1.85 euros. A taxi for up to four is 13 to 20 euros, with a supplement for cases and at night. Cars called by telephone wait on the departures' floor.\n\n" + table(["To", "Metro min", "Change at", "On foot m", "Taxi min", "Taxi euros", "Bus", "Last"], [[f"{a} {b}", r.randrange(20, 60), r.choice(["Alameda", "Saldanha", "Sao Sebastiao"]), r.randrange(100, 1400, 50), r.randrange(10, 35), f"{r.randrange(12, 18)}-{r.randrange(19, 26)}", r.choice([705, 722, 728, 744, 783]), f"{r.randrange(22, 24)}:{r.randrange(0, 60, 5):02}"]
          for a in ["Estrela", "Graca", "Bairro Alto", "Alfama", "Belem", "Campo de Ourique", "Baixa", "Lapa", "Arroios", "Parque"] for b in ["north", "south", "square", "garden", "church", "market", "tram stop"]]), ("https://www.lisboanotes.example/airport", "From the airport"))
    write("fado", "Houses of fado\n\n" + "\n\n".join(f"{r.choice(['Casa', 'Tasca', 'Adega', 'Clube'])} {r.choice(['do', 'da'])} {w} {n}, {r.choice(['Alfama', 'Mouraria', 'Bairro Alto', 'Madragoa'])}. {r.choice(['Dinner included', 'Minimum spend', 'Free, a hat goes round'])}, {r.randrange(15, 70)} euros a head. From {r.choice(['20:00', '20:30', '21:00', '21:15'])}. {r.randrange(18, 90)} seats. {r.choice(['Nobody talks while they sing.', 'Kitchen until eleven.', 'Closed on Mondays.', 'Two singers and two guitars.', 'Amateurs on Thursdays.'])} {r.choice(['Book by telephone.', 'Book two days before.', 'No bookings.'])}" for w in WORDS for n in ("Velha", "Nova")), ("https://www.lisboanotes.example/fado", "Houses of fado"))
    write("ups", "SPS 900 ONE  firmware 02.18  installed 2020-10-02\nself test  battery load  result\n" + "\n".join(f"2026-{m:02}-{d:02} 03:00  test  load {r.randrange(18, 26)} %  battery {max(20, 100 - (m * 7) + r.randrange(-3, 3))} %  held {max(2, 12 - m)} min of 11  {'OK' if m < 7 else 'REPLACE BATTERY'}" for m in range(1, 12) for d in range(1, 29, 3) if m < 11 or d < 5))
    write("memory", "HP ProLiant MicroServer Gen8: what memory it takes\nTwo slots, 16 GB at most. DDR3 ECC UDIMM alone. RDIMM and LRDIMM do not start.\n\n" + table(["Module", "GB", "Kind", "Speed", "Volts", "Starts", "Reported by", "Price"], [[f"{r.choice(['Kingston', 'Crucial', 'Samsung', 'Hynix', 'Micron'])} {r.randrange(10000, 99999)}", (g := r.choice([2, 4, 8])), (k := r.choice(["ECC UDIMM", "ECC UDIMM", "RDIMM", "UDIMM"])), r.choice(["10600", "12800"]) + {"ECC UDIMM": "E", "RDIMM": "R", "UDIMM": "U"}[k], r.choice(["1.35", "1.5"]), {"ECC UDIMM": "yes", "RDIMM": "no", "UDIMM": "sometimes"}[k], r.randrange(1, 60), g * 5 + r.randrange(0, 9)] for _ in range(125)]), ("https://www.memoria.example/hp-microserver-gen8", "Memory for the MicroServer Gen8"))
    checks = ["Mains tap of the flat closed: the meter of the building goes on turning.", "Taps, cistern and washing machine of the third floor: dry, no loss in thirty minutes.", "Kitchen wall opened at 40 centimetres from the floor: the common downpipe is cracked at a joint.", "Pressure held in the flat's own pipes: 6 bar for twenty minutes, no fall.", "Humidity of the ceiling below: high around the common pipe, low elsewhere."]
    write("plumber", "REPORT OF A VISIT\n24 July 2026. Lampisteria Fàbregas, Figueres. Signed: Llorenç Fàbregas.\nAsked for by the tenant of the third floor.\n\n" + "\n".join(f"{i + 1}. {c}" for i, c in enumerate(checks)) + "\n\nThe water comes from the building's common pipe. The flat's own installation has no fault.\n\nReadings\n" + table(["Point", "Floor", "Humidity %", "Temp", "Hour"], [[f"P{i}", r.choice(["2nd, ceiling", "3rd, wall", "3rd, floor"]), r.randrange(11, 95), r.randrange(22, 27), f"{10 + i // 30}:{i * 2 % 60:02}"] for i in range(90)]))
    write("vans", "Vans by the day\nEuros with tax. 100 kilometres are in it, and each more costs 0.22. The full cover brings the excess to nothing.\n\n" + table(["Van", "m3", "Payload kg", "Licence", "Lift", "A day", "Weekend", "Excess", "Full cover"], [[f"{r.choice(['Ducato', 'Transit', 'Master', 'Sprinter', 'Berlingo', 'Trafic'])} {r.randrange(2017, 2026)}", r.choice([4, 6, 8, 10, 12, 14, 20]), r.randrange(600, 1500, 50), "B", r.choice(["yes", "no", "no"]), r.randrange(48, 99), r.randrange(100, 190), r.choice([600, 750, 900]), r.randrange(12, 29)] for _ in range(140)]), ("https://www.furgos.example/figueres", "Vans by the day"))
    write("spices", "Hot spiced apple juice for many\nFor each litre: a stick of cinnamon, two cloves, some orange or lemon, a slice of ginger. Warm it, do not boil it.\n\n" + table(["Litres", "Cups of 180 ml", "Cinnamon sticks", "Cloves", "Oranges", "Ginger g", "Minutes to 70 degrees at 2 kW", "At 1.5 kW"], [[n, int(n * 5), n, n * 2, max(1, n // 5), n * 6, round(n * 2.1), round(n * 2.8)] for n in range(2, 90)]) + "\n\nWhat readers wrote\n" + "\n".join(f"- {r.choice(['We made', 'Last year we sold', 'I kept back', 'Our school warmed'])} {r.randrange(10, 90)} litres; {r.choice(['the ginger was too strong', 'the urn kept it at 75 degrees', 'nobody missed the sugar', 'cloudy juice looks better', 'the cloves were in a bag'])}." for _ in range(45)), ("https://www.festkitchen.example/spiced-apple", "Spiced apple juice"))
    law = ["A picture in which a child can be recognised is personal data of the child.", "Under fourteen the parents or guardians consent.", "The consent names what the picture is for, who gets it and how long it is kept.", "A consent for the school's own pages does not reach a newspaper or a magazine.", "Whoever consented may take it back at any time, and it holds from then on.", "At an act open to the public a general view may be shown; a portrait of one child may not.", "The school keeps a list of the pupils without consent and gives it to whoever takes the pictures."]
    write("images", "Pictures of pupils\n\n" + "\n\n".join(f"{i + 1}. {x}" for i, x in enumerate(law)) + "\n\nQuestions that schools sent\n\n" + "\n\n".join(f"{r.choice(['May we', 'May a parent', 'May the town', 'May a club'])} {r.choice(['film the concert', 'show the class photo on the web', 'send pictures by WhatsApp', 'print a calendar', 'put pictures in the hall'])}? {say(law, 2)}" for _ in range(24)), ("https://www.proteccio-dades.example/escoles/imatges", "Pictures of pupils"))
    write("organisers", "Programs that put photos in order\n\n" + "\n\n".join(f"{r.choice(WORDS).lower()}-{r.choice(['sort', 'photos', 'organise', 'import'])} {r.randrange(0, 5)}.{r.randrange(0, 20)}. {r.choice(['Moves', 'Moves', 'Copies', 'Links'])} files by {r.choice(['date', 'camera', 'place', 'date and camera'])}. {r.choice(['Keeps a database of its own.', 'Keeps nothing but the files.', 'Writes a file beside each photo.'])} {r.choice(['Reads EXIF through exiftool.', 'Reads EXIF by itself, not from raw files.', 'Reads the time of the file.'])} {r.choice(['Finds doubles by hash.', 'Leaves doubles alone.', 'Asks at each double.'])} Pattern: {r.choice(['%Y/%m/%d', '%Y/%m', '%Y-%m-%d_%H%M%S', '{{camera}}/{{year}}'])}. Last change {r.randrange(2016, 2027)}." for _ in range(34)), ("https://docs.fotohash.example/organisers", "Programs that put photos in order"))
    write("pytest", "Temporary folders\nThe tmp_path fixture gives a test an empty folder of its own, a pathlib.Path. The last three runs are kept.\n\n" + "\n\n".join(f"def test_{r.choice(['reads', 'writes', 'names', 'links', 'skips'])}_{r.choice(['a_file', 'two_files', 'nothing', 'a_folder', 'a_double'])}_{i}(tmp_path):\n    source = tmp_path / \"{r.choice(['in', 'old', 'a'])}{i}.txt\"\n    source.write_text(\"{r.choice(['content', 'hello', 'x'])}\")\n    {r.choice(['copy', 'link', 'rename'])}(source, tmp_path / \"out{i}.txt\")\n    assert (tmp_path / \"out{i}.txt\").{r.choice(['exists()', 'read_text() == source.read_text()', 'stat().st_ino == source.stat().st_ino'])}" for i in range(30)), ("https://docs.pytest.example/tmp_path", "Temporary folders"))
    write("sitters", "Carers of dogs and cats who come to your house\n\n" + table(["Name", "Town", "Visits a day", "Gives medicine", "Stays the night", "Experience y", "Marks of 5", "Euros a day"], [[f"{r.choice(['Marta', 'Joel', 'Berta', 'Nora', 'Iris', 'Marc', 'Gina', 'Roger', 'Txell'])} {r.choice('ABCDEFGHJKLMNPRSTV')}.", r.choice(["Girona", "Salt", "Banyoles", "Olot", "Celrà"]), r.choice([1, 2, 2, 3]), r.choice(["yes", "no", "pills only"]), r.choice(["yes", "no"]), r.randrange(0, 15), f"{r.uniform(3.6, 5):.1f}", r.randrange(14, 36)] for _ in range(140)]), ("https://www.cuidamascotas.example/girona", "Carers"))
    write("ramps", "Ramps for the car\nA slope over 25 degrees is too steep for an old dog.\n\n" + table(["Ramp", "Length cm", "Width cm", "Carries kg", "Weighs kg", "Surface", "Folds", "Slope at a boot of 60 cm", "Price"], [[f"{r.choice(WORDS)} {r.randrange(300, 990)}", (n := r.choice([120, 150, 160, 183, 200])), r.randrange(35, 50), r.choice([40, 60, 75, 90, 110]), f"{r.uniform(3, 9):.1f}", r.choice(["carpet", "sand paper", "rubber", "smooth"]), r.choice(["in two", "in three", "slides"]), f"{round(60 / n * 57.3 * 1.03)} degrees", r.randrange(59, 140)] for _ in range(118)]), ("https://www.gosivia.example/rampes", "Ramps"))
    plan = ["What the company has paid in belongs to the member after two years of service.", "A member who leaves may keep the sum in the plan, where it goes on being invested, or move it to another plan.", "A move is not taxed and takes no more than twenty days.", "The sum can be drawn at retirement, in long unemployment, in grave illness, and what is older than ten years at any time.", "Once a year each member is told what the plan holds for them.", "The plan's costs are at most 0.85 per cent a year."]
    write("pension", "RULES OF THE WORKS PENSION PLAN\n\n" + "\n\n".join(f"Article {i + 1}. {x}" for i, x in enumerate(plan)) + "\n\nWhat the plan was worth, month by month\n" + table(["Month", "Paid in", "Earned", "Costs", "Held"], [[f"{2017 + i // 12}-{i % 12 + 1:02}", "37.40", f"{r.uniform(-60, 80):.2f}", f"{r.uniform(.4, 3):.2f}", f"{4100 * (i + 1) / 116:,.2f}"] for i in range(116)]))
    write("courses", "Courses for people in laboratories\n\n" + table(["Course", "Hours", "How", "Begins", "Places", "Price"], [["Statistical process control", 40, "online", "February", 25, 380], ["Internal audits, ISO 9001", 24, "in class", "March", 15, 420]] + [[f"{r.choice(['Chromatography', 'Colour measurement', 'Calibration', 'Safety with solvents', 'Spreadsheets', 'Microscopy', 'Sampling', 'Validation', 'Rheology'])} {r.choice(['I', 'II', 'for beginners', 'in practice'])}", r.randrange(8, 80, 4), r.choice(["online", "in class", "both"]), r.choice(["January", "March", "April", "May", "October"]), r.randrange(8, 30), r.randrange(90, 900, 10)] for _ in range(130)]), ("https://www.formacio-lab.example/cursos", "Courses"))
    write("trial", "The trial period in the chemical industry\nThe group is written in the contract. A trial period that is not written does not exist.\n\n" + table(["Group", "Who", "Trial period"], [[g, w, t] for g, w, t in [(1, "helpers", "15 days"), (2, "operators", "1 month"), (3, "operators with a trade", "1 month"), (4, "assistants", "2 months"), (5, "technicians", "3 months"), (6, "technicians in charge", "4 months"), (7, "with a degree", "6 months"), (8, "with a degree, in charge", "6 months")]]) + "\n\nLeast pay by group and year of service, euros a year\n" + table(["Group", "Year", "Pay", "Night extra", "Shift extra"], [[g, y, f"{15000 + g * 2300 + y * 140:,}", f"{r.uniform(1, 3):.2f}", f"{r.uniform(.5, 2):.2f}"] for g in range(1, 9) for y in range(1, 26)]), ("https://www.convenis.example/quimica/periode-prova", "The trial period"))
    write("seats", "Children in the car\nUp to 135 centimetres a child rides in a seat that fits its size, in the back. R129 is the newer rule, by size; R44 the older, by weight.\n\n" + table(["Seat", "Rule", "From cm", "To cm", "Fixed by", "Back", "Mark side", "Mark front", "Price"], [[f"{r.choice(WORDS)} {r.choice(['Kid', 'Fix', 'Pro', 'Up'])}", r.choice(["R129", "R129", "R44"]), (a := r.choice([40, 76, 100])), {40: 87, 76: 106, 100: 150}[a], r.choice(["isofix", "belt", "isofix and leg"]), r.choice(["yes", "no"]), f"{r.uniform(1.4, 4):.1f}", f"{r.uniform(1.4, 4):.1f}", r.randrange(35, 390)] for _ in range(130)]), ("https://www.transit.example/seients-infantils", "Children in the car"))
    write("parking", "The residents' zone\n\n1. The holder is on the register of the town at an address inside the zone.\n2. The car is in the holder's name and pays its road tax in the town.\n3. No fine of the zone is unpaid.\n4. The card costs 36 euros a year and is asked for on the web or at the office. It takes ten days.\n5. One card a person, two a household.\n\nStreets\n" + table(["Street", "Zone", "Places", "Hours", "Visitors", "From"], [[f"{r.choice(['Carrer', 'Plaça', 'Passeig'])} {r.choice(['de', 'del'])} {w} {n}", r.choice("ABCD"), r.randrange(6, 90), r.choice(["9-14, 16-20", "all day", "9-20"]), r.choice(["2 h", "1 h", "none"]), r.choice(["now", "July", "September"])] for w in WORDS for n in ("north", "south", "end", "square", "steps")]), ("https://www.ajuntament.example/tramits/zona-verda", "The residents' zone"))
    must = ["the contract in two copies, signed on each page", "the identity card of both", "the registration certificate", "the technical card with the last inspection", "the receipt of this year's road tax", "a certificate that nothing is owed on the car", "proof that the price was paid"]
    write("papers", "Buying a car from a private person\n\n" + "\n".join(f"- {m}" for m in must) + "\n\nThe buyer pays the transfer tax and then changes the name, within thirty days. The seller reports the sale.\n\nValue of cars for the tax, new, by model\n" + table(["Model", "From", "To", "cc", "Cylinders", "Fuel", "kW", "Fiscal hp", "Euros new"], [[f"{r.choice(['OCTAVIA', 'LEON', 'AURIS', 'FOCUS', 'ASTRA', 'GOLF', 'MEGANE'])} {r.choice(['COMBI', 'ST', 'SW', 'ESTATE'])} {r.choice(['1.0', '1.2', '1.4', '1.6', '2.0'])}", r.randrange(2011, 2015), r.randrange(2016, 2021), r.choice([999, 1197, 1395, 1598, 1968]), r.choice([3, 4]), r.choice("GDH"), r.randrange(63, 135), f"{r.uniform(7, 14):.2f}", f"{r.randrange(15, 29)},{r.randrange(1, 9)}00"] for _ in range(110)]), ("https://www.transit.example/compra-venda", "Buying a car"))
    write("kits", "First kits for soldering\n\n" + table(["Kit", "Age", "Joints", "Minutes", "Battery", "Needs besides", "Price"], [[f"{r.choice(['Torch', 'Radio', 'Siren', 'Dice', 'Clock', 'Badge', 'Robot', 'Metronome'])} {r.choice(WORDS)}", f"{r.randrange(8, 15)}+", r.randrange(3, 120), r.randrange(15, 240, 5), r.choice(["2 x AA", "9 V", "CR2032", "USB"]), r.choice(["iron", "iron, cutter", "iron, cutter, meter"]), f"{r.randrange(3, 42)}.90"] for _ in range(125)]), ("https://www.electronica.example/kits/infantil", "First kits"))
    write("library", "Lending\n\nThirty things for thirty days. A loan can be made longer three times unless somebody waits. There is no fine in money. Whoever returns late is left out of lending for as many days as each thing was late. Electronic loans stay open.\n\nBranches\n" + table(["Library", "Monday", "Tuesday to Friday", "Saturday", "Telephone", "Return box"], [[f"{w} {n}", r.choice(["closed", "16-20"]), r.choice(["10-20", "9-21", "16-20"]), r.choice(["10-14", "closed", "10-20"]), f"972 555 {r.randrange(100, 999)}", r.choice(["yes", "no"])] for w in WORDS for n in ("Central", "North", "School", "Harbour", "Station")]), ("https://www.biblioteques.example/prestec", "Lending"))


OUT.mkdir(exist_ok=True)
for make in (bathroom, lisbon, server, deposit, stall, photos, dog, work, car, sundry, second):
    make()
print("\n".join(f"{p.stat().st_size:6} {p.name}" for p in sorted(OUT.glob("*.txt"))))

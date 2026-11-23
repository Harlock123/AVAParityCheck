#!/usr/bin/env python3
"""Makes AVA Parity Check's sample data: made-up Old and New extracts with known differences of every class.

Every name, number and address here is invented. Run it from anywhere (python3 samples/make_samples.py); it writes
next to itself and gives the same files every time (a fixed random seed). The tests count on the differences it seeds.
"""
import csv
import datetime as dt
import json
import os
import random
import sqlite3

HERE = os.path.dirname(os.path.abspath(__file__))
rnd = random.Random(20261123)

FIRST = ["Ana", "Ben", "Carla", "Dev", "Elena", "Farid", "Grace", "Hugo", "Ines", "Jonah", "Kira", "Liam", "Maya", "Noor",
         "Omar", "Priya", "Quinn", "Rosa", "Sam", "Tara", "Umar", "Vera", "Wes", "Ximena", "Yusuf", "Zoe"]
LAST = ["Abbott", "Barros", "Chen", "Dlamini", "Eriksen", "Fofana", "Garcia", "Hughes", "Ito", "Jensen", "Kowalski",
        "Lindqvist", "Moreau", "Nakamura", "Okafor", "Petrov", "Quispe", "Rahman", "Santos", "Tanaka", "Ueda", "Vargas",
        "Walsh", "Xu", "Yilmaz", "Zielinski"]
CITIES = ["Ashford", "Brookvale", "Cedar Falls", "Dunmore", "Elm Grove", "Fairhaven", "Springfield Heights",
          "Glenwood", "Harbor Point", "Lakeside Junction", "Millbrook", "North Riverside"]
PLANS = [("BRZ", "Bronze", "210.00"), ("SLV", "Silver", "320.00"), ("GLD", "Gold", "455.00"), ("PLT", "Platinum", "610.00"),
         ("HSA", "HSA Saver", "180.00"), ("SNR", "Senior Plus", "275.00"), ("CHD", "Child", "95.00"), ("FAM", "Family", "890.00"),
         ("CAT", "Catastrophic", "120.00"), ("DEN", "Dental Only", "42.00")]
GENDER = {"M": "Male", "F": "Female", "U": "Unknown"}
DIAGNOSES = ["Essential hypertension", "Type 2 diabetes mellitus without complications", "Acute upper respiratory infection",
             "Low back pain", "Major depressive disorder, single episode, mild", "Routine child health examination",
             "Hyperlipidemia, unspecified", "Encounter for immunization"]
PROCEDURES = ["99213", "99214", "99203", "90471", "80053", "93000", "71046", "97110"]


def write(path, header, rows):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f, lineterminator="\n")
        w.writerow(header)
        w.writerows(rows)


def phone():
    return f"555-{rnd.randint(100, 999):03d}-{rnd.randint(0, 9999):04d}"


# ───────────── members: by key (member_id), with a renamed column and every row-level kind ─────────────
members_old, members_new = [], []
for i in range(300):
    mid = f"M{1001 + i}"
    first, last = rnd.choice(FIRST), rnd.choice(LAST)
    gender = rnd.choice("MFMFMFU")
    born = dt.date(1940, 1, 1) + dt.timedelta(days=rnd.randint(0, 29000))
    plan = rnd.choice(PLANS)[0]
    cents = rnd.choice([11, 23, 37, 49, 61, 73, 87, 99, 14, 26, 38, 52, 64, 76, 88])  # never 0 in the last place
    premium = f"{rnd.randint(80, 900)}.{cents:02d}"
    city = rnd.choice(CITIES)
    ph = phone()
    enrolled = dt.date(2018, 1, 1) + dt.timedelta(days=rnd.randint(0, 2900))
    old = [mid, first, last, gender, born.isoformat(), plan, premium, city, ph, enrolled.isoformat()]
    new = [mid, first, last, GENDER[gender], born.isoformat(), plan, premium, city, ph, enrolled.strftime("%m/%d/%Y")]
    if i % 10 == 0:                                   # rounding: 30 premiums to 1 place
        new[6] = f"{round(float(premium) + 1e-9, 1):.1f}"
    if i % 50 == 7:                                   # whitespace: 6 last names padded
        new[2] = last + "  "
    if i % 25 == 3 and len(city) <= 12:               # case: city upper-cased
        new[7] = city.upper()
    elif len(city) > 12:                              # truncation: every long city cut to 12
        new[7] = city[:12]
    if i % 40 == 11:                                  # null vs empty: 8 phones
        old[8], new[8] = "NULL", ""
    if i in (150, 151):                               # other: two hand-typed corrections
        new[1] = {150: "Annabel", 151: "Bartholomew"}[i]
    members_old.append(old)
    members_new.append(new)
# three members dropped by the new system, two it added
dropped = members_old[-3:]
members_new = members_new[:-3]
members_new.append(["M1301", "Pat", "Doyle", "Unknown", "1990-05-05", "SLV", "320.50", "Ashford", "555-200-1000", "01/02/2026"])
members_new.append(["M1302", "Lee", "Ortiz", "Female", "1985-07-17", "GLD", "455.25", "Dunmore", "555-200-1001", "01/03/2026"])
write(f"{HERE}/members_old.csv", ["member_id", "first_name", "last_name", "gender", "birth_date", "plan_code", "monthly_premium", "city", "phone", "enrolled_on"], members_old)
write(f"{HERE}/members_new.csv", ["member_id", "first_name", "last_name", "sex", "birth_date", "plan_code", "monthly_premium", "city", "phone", "enrolled_on"], members_new)

# ───────────── claims: composite key (claim_id, line_no), numbers and dates ─────────────
claims_old, claims_new = [], []
n = 0
claim = 5001
while n < 400:
    lines = rnd.randint(1, 3)
    for line in range(1, lines + 1):
        if n >= 400:
            break
        member = rnd.choice(members_old)[0]
        served = dt.date(2026, 1, 1) + dt.timedelta(days=rnd.randint(0, 300))
        proc = rnd.choice(PROCEDURES)
        billed = f"{rnd.randint(40, 900)}.{rnd.choice([10, 25, 40, 55, 70, 85, 95]):02d}"
        status = rnd.choice("PPPPPPDDA")
        whole = n % 37 == 2
        paid = "0.00" if status == "D" else (f"{rnd.randint(30, 600)}.00" if whole else f"{rnd.randint(30, 600)}.{rnd.choice([15, 35, 45, 65, 85]):02d}")
        diag = rnd.choice(DIAGNOSES)
        old = [f"C{claim}", str(line), member, served.isoformat(), proc, billed, paid, status, diag]
        new = list(old)
        if status == "A" and paid != "0.00":           # sign flip: adjustments posted the other way
            new[6] = "-" + paid
        if proc == "99214" and n % 3 == 0:              # constant offset: +10.00 on a third of 99214 lines
            new[5] = f"{float(billed) + 10:.2f}"
        if n % 60 == 5:                                 # constant offset in days: service date a day late
            new[3] = (served + dt.timedelta(days=1)).isoformat()
        if whole and status != "A" and status != "D":   # number format: whole amounts without .00
            new[6] = paid[:-3]
        if len(diag) > 30:                              # truncation: diagnosis cut to 30 characters
            new[8] = diag[:30]
        if n in (101, 202, 303) and status == "P":      # other: three paid amounts simply different
            new[6] = f"{float(paid) + (7.13, 21.4, 3.99)[(n // 101) - 1]:.2f}"
        claims_old.append(old)
        claims_new.append(new)
        n += 1
    claim += 1
lost = [claims_new.pop(17), claims_new.pop(250)]
claims_new.append(["C9999", "1", "M1001", "2026-10-01", "99213", "120.00", "95.00", "P", "Essential hypertension"])
header = ["claim_id", "line_no", "member_id", "service_date", "procedure_code", "billed_amount", "paid_amount", "status", "diagnosis"]
write(f"{HERE}/claims_old.csv", header, claims_old)
write(f"{HERE}/claims_new.csv", header, claims_new)

# ───────────── providers: no shared key (the new system made new ids), fuzzy matching ─────────────
SPECIALTIES = ["Family Medicine", "Cardiology", "Pediatrics", "Dermatology", "Orthopedics", "Psychiatry", "Oncology", "Neurology"]
STREETS = ["Oak", "Maple", "Cedar", "Pine", "Birch", "Willow", "Elm", "Hawthorn", "Juniper", "Spruce"]
prov_old, prov_new = [], []
used = set()
for i in range(60):
    while True:
        first, last = rnd.choice(FIRST), rnd.choice(LAST)
        if (first, last) not in used:
            used.add((first, last))
            break
    spec = rnd.choice(SPECIALTIES)
    num = rnd.randint(10, 9999)
    street = f"{num} {rnd.choice(STREETS)} Street"
    city = rnd.choice(CITIES)
    ph = phone()
    prov_old.append([f"Dr. {first} {last}", spec, street, city, ph])
    name_new = f"{first} {last}" if i % 3 else f"{last}, {first}"
    street_new = street.replace(" Street", " St") if i % 2 else street
    ph_new = f"({ph[:3]}) {ph[4:]}" if i % 4 == 1 else ph
    prov_new.append([name_new, spec, street_new, city, ph_new, f"P-{7000 + i}"])
prov_new = [p for k, p in enumerate(prov_new) if k not in (12, 40)]     # two providers not carried over
prov_new.append(["Zane Holloway", "Radiology", "1 Market Square", "Glenwood", "555-777-0101", "P-7999"])
rnd.shuffle(prov_new)
write(f"{HERE}/providers_old.csv", ["provider_name", "specialty", "street", "city", "phone"], prov_old)
write(f"{HERE}/providers_new.csv", ["name", "specialty", "street", "city", "phone", "provider_ref"], prov_new)

# ───────────── a folder pair: plans as a table, a summary as text, a file on each side only ─────────────
plans_old = [[c, name, p] for c, name, p in PLANS]
plans_new = [list(p) for p in plans_old]
plans_new[2][2] = "455.0"           # number format
plans_new[5][1] = "Senior Plus "    # whitespace
write(f"{HERE}/folders/old/plans.csv", ["plan_code", "plan_name", "base_premium"], plans_old)
write(f"{HERE}/folders/new/plans.csv", ["plan_code", "plan_name", "base_premium"], plans_new)
summary_old = ["Monthly membership summary", "Period: 2026-10", "Active members: 297", "New enrolments: 14",
               "Terminations: 9", "Total premium: 61234.55", "End of report"]
summary_new = list(summary_old)
summary_new[2] = "Active members:  297"          # whitespace inside
summary_new[5] = "Total premium: 61234.6"        # rounding
summary_new.insert(6, "Generated by the new platform")
for side, lines in (("old", summary_old), ("new", summary_new)):
    with open(f"{HERE}/folders/{side}/summary.txt", "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
with open(f"{HERE}/folders/old/legacy_audit.txt", "w", encoding="utf-8", newline="\n") as f:
    f.write("Audit trail written by the old batch job.\n")
with open(f"{HERE}/folders/new/load_stats.txt", "w", encoding="utf-8", newline="\n") as f:
    f.write("rows_loaded=297\n")

# ───────────── a SQLite pair: the legacy database and its migration ─────────────
def make_db(path, members, claims, plans, providers):
    if os.path.exists(path):
        os.remove(path)
    db = sqlite3.connect(path)
    db.executescript("""
        CREATE TABLE plans (plan_code TEXT PRIMARY KEY, plan_name TEXT NOT NULL, base_premium NUMERIC NOT NULL);
        CREATE TABLE members (member_id TEXT PRIMARY KEY, first_name TEXT, last_name TEXT, gender TEXT, birth_date TEXT,
                              plan_code TEXT REFERENCES plans(plan_code), monthly_premium NUMERIC, city TEXT);
        CREATE TABLE claims (claim_id TEXT, line_no INTEGER, member_id TEXT REFERENCES members(member_id), service_date TEXT,
                             procedure_code TEXT, billed_amount NUMERIC, paid_amount NUMERIC, status TEXT,
                             PRIMARY KEY (claim_id, line_no));
        CREATE TABLE providers (provider_name TEXT, specialty TEXT, city TEXT);
    """)
    db.executemany("INSERT INTO plans VALUES (?,?,?)", plans)
    db.executemany("INSERT INTO members VALUES (?,?,?,?,?,?,?,?)", members)
    db.executemany("INSERT INTO claims VALUES (?,?,?,?,?,?,?,?)", claims)
    db.executemany("INSERT INTO providers VALUES (?,?,?)", providers)
    db.commit()
    db.close()


legacy_members = [[r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7]] for r in members_old[:120]]
rebuilt_members = [list(r) for r in legacy_members]
for k in (4, 44, 84):
    rebuilt_members[k][6] = f"{float(rebuilt_members[k][6]) + 0.01:.2f}"   # three premiums a cent out
rebuilt_members[60][3] = "F" if rebuilt_members[60][3] != "F" else "M"
legacy_claims = [[c[0], int(c[1]), c[2], c[3], c[4], c[5], c[6], c[7]] for c in claims_old[:150]]
rebuilt_claims = legacy_claims[:-2]
make_db(f"{HERE}/legacy.db", legacy_members, legacy_claims, [tuple(p) for p in PLANS], [(p[0], p[1], p[3]) for p in prov_old])
make_db(f"{HERE}/rebuilt.db", rebuilt_members, rebuilt_claims, [tuple(p) for p in PLANS], [(p[0], p[1], p[3]) for p in prov_old[:-1]])

# An AVAQueryBuilder query on the legacy database (its SQLite file is found beside the .qry).
qry = {
    "ConnectionString": "Data Source=legacy.db",
    "Engine": "Sqlite",
    "LookupOrdinal": 0,
    "Entities": [{
        "Id": "e1", "Label": "main.members", "X": 20, "Y": 20, "Width": 160, "Height": 40, "EntityType": "Table",
        "TableSource": {"TableName": "main.members", "IsView": False,
                        "SelectedColumns": ["member_id", "first_name", "last_name", "plan_code", "monthly_premium"], "ColumnAliases": {}},
    }],
    "Connectors": [],
}
with open(f"{HERE}/legacy-members.qry", "w", encoding="utf-8") as f:
    json.dump(qry, f, indent=2)

print("members:", len(members_old), "old,", len(members_new), "new; dropped", [d[0] for d in dropped])
print("claims:", len(claims_old), "old,", len(claims_new), "new; lost", [(l[0], l[1]) for l in lost])
print("providers:", len(prov_old), "old,", len(prov_new), "new")

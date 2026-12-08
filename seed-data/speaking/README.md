# Speaking Seed Data

TOEIC Speaking content for TOEICMaster: **3 distinct full tests** and a **practice bank**, ready to load through the Admin API.

**How to load:** see the [Speaking seed data runbook](../../docs/runbooks/speaking-seed-data.md). Merging this folder changes no database. Loading runs only when `scripts/seed-speaking-data.py` is executed by hand.

## Files

| Path | Content | Matches |
| --- | --- | --- |
| `tests/SPK-TEST-0x.json` | 3 tests, DIRECT mode, 7 content groups / 11 questions each | body of `POST /api/v1/admin/speaking/tests` |
| `practice_bank.json` | 23 practice exercises (P1 ×5, P2 ×6, P3 ×4, P4 ×4, P5 ×4) | body of `POST /api/v1/admin/speaking/exercises` |
| `images/*.jpg` | 12 Part 2 pictures, one per item, none reused | uploaded via `POST /api/v1/admin/speaking/media/images` |
| `images/ATTRIBUTION.csv` | author, licence and source of every picture | |

`imageFile` (relative to this folder) stands in for `imageAssetId`; the seed script uploads the image and substitutes the id.

## Tests

| Test | Part 1 (Q1-2) | Part 2 (Q3-4) | Part 3 (Q5-7) | Part 4 (Q8-10) | Part 5 (Q11) |
| --- | --- | --- | --- | --- | --- |
| SPK-TEST-01 | Train announcement · Gym advertisement | Vegetable market · Team working on laptops | Using smartphones | Business trip itinerary | Large or small company |
| SPK-TEST-02 | Weather report · Walking tour | Train station · Chef in a kitchen | Public parks | Community center class schedule | Part-time jobs for students |
| SPK-TEST-03 | Business news · Hotel information | Demolition site · Barista | Shopping online | Candidate profile | Most important quality of a manager |

No passage, question, prompt or image is repeated across the tests, the practice bank, or the existing `SAMPLE-*` data.

## Conventions

- Follows the existing `SAMPLE-*` data:
  - `topic` and `rubricNotes` are in Vietnamese;
  - prompts and Part 2-5 `modelAnswer`s are in English;
  - the Part 1 `modelAnswer` is a Vietnamese reading guide.
- Timing follows `SpeakingTiming`: 618 s of preparation and response per test.

## Sources and Licences

- **Text:** original content written in the TOEIC Speaking format. Nothing is copied from ETS tests or prep books. People and companies are fictional.
- **Images:** Wikimedia Commons, CC0, Public domain, CC BY or CC BY-SA only.
  - **CC BY / CC BY-SA images require attribution when shown publicly.** The details are in `images/ATTRIBUTION.csv`.
  - All pictures were converted to grayscale, like the pictures in the real TOEIC Speaking test. The change is recorded in the `changes` column, as CC BY / CC BY-SA require.

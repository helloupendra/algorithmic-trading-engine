# Research notebook

An idea, the candles to test it on, the Python that tests it, and what came out, on one page. **Research › Notebook**
(`/research/notebook`), for admins. The drawing boards that lived at this address are at `/research/notebook/boards`,
unchanged.

A cell is a **note** (Markdown), a **data** line or **Python**. Data and Python cells both run as Python; the two names
only say what a cell is for.

## Running

Running a cell runs the whole notebook from its top down to that cell, in a fresh Python. Nothing is left over from an
earlier run, so a result never depends on the order things were clicked in, and the notebook gives the same answer to
the next reader. The page keeps what each cell made together with the code that made it, and marks a result whose
cell, or any cell above it, has changed since.

A run stops at the first error and says which line it was. One run at a time on the desk. A cell may take 60 seconds
and 1 GB of memory, a run 180 seconds.

The page saves by itself a moment after the last change. Every save counts the version up and states the version it
started from: when the notebook was saved in another window first, nothing is overwritten, and the page asks which one
to keep.

## What a cell can use

`pd` and `np` are there already, and `fno`:

| Call | Gives |
|---|---|
| `fno.futures("NIFTY", "5m", "2026-12-01", "2026-12-24")` | the nearest monthly future of each day, as it traded, with a `contract` column |
| `fno.index("NIFTY", "15m", "2024-01-01", "2024-12-31")` | an index; up to six years in one line |
| `fno.option("NIFTY", 25900, "CE", "2026-12-08", "1m")` | one strike on one day, in that day's nearest expiry, with open interest, implied volatility and the index |
| `candles.days()`, `candles.day("2026-12-08")` | the trading days, each with a `date` |
| `day.between("09:15", "09:30")` | the candles that start in that time, the end left out |
| `day.close_at("15:15")` | the last price known at 15:15 |
| `fno.bars(rows, title="...")` | a bar for each `(label, value)` |
| `fno.chart(day, lines=[...], marks={"09:35": "BUY CE"})` | candles with levels and marks |

NIFTY, BANKNIFTY and SENSEX, in candles of 1, 3, 5, 15, 30 minutes or an hour, counted from 09:15 IST to 15:30.
Candles are pandas DataFrames indexed by the IST time each one starts.

Each data line says how many candles and days it gave and what is missing. "Missing" is counted against the exchange's
own calendar, so a day the desk did not record is named, never passed over.

## Nothing from the future

- Only minutes that have closed are given, whatever the date asked for.
- A future is chosen for each day by the expiry the exchange had published. Contracts are not joined or adjusted
  backwards: every price is one that traded.
- `close_at` leaves out a candle that was still forming at that time.

A cell can still look ahead inside the candles it already holds, as `day.high.max()` does. Data cannot prevent that; a
backtest, which hands a script one closed candle at a time, does.

## The locked box

A notebook is code somebody typed, running on the machine that runs the live desk. Each run is one container that has:

- no network, no keys, no environment of the desk and no file of it but `box.py` and `fno.py`;
- a read-only file system, no privileges, one CPU at the lowest share, 1 GB of memory and 64 processes;
- `timeout` as its first process, so it ends by itself even if everything that started it is gone.

`notebook_box/host.py`, outside the box, answers three questions on its pipe: an index, a future, an option. Each is a
fixed query on a read-only connection. A cell sends a name, dates and a strike, and never SQL. What the box sends back
is rebuilt field by field, counted and cut before it is shown. Nothing a cell can call reaches a run, an order or a
broker.

The image is an empty folder tree made on the machine at the first run; nothing is downloaded. Python and its packages
are the machine's own, laid over it read-only. Where there is no Docker the run is refused: there is no unlocked way.

## Where things are

| | |
|---|---|
| Page | `web/src/pages/notebook/ResearchNotebookPage.tsx`, `CodeEditor.tsx`, `CellOutputs.tsx`; rules in `web/src/lib/notebook.ts` |
| API | `NotebooksController`, `Services/Notebooks/` (cells, the one run, the host process); admins only |
| Table | `research_notebooks`: cells and results as text, `Version` as the lock |
| Python | `src/AlgoTrading.PythonEngine/notebook_box/` |
| Tests | `test_notebook_box.py`, `NotebooksTests.cs`, `notebook.test.ts` |

The API starts the host and reads its events; the page asks for the events it does not have yet, so a run goes on when
the page is closed. Closing the host's input is how a run is stopped, and that also happens by itself if the API ends.

## Not built yet

Older versions of a notebook, `.ipynb` and `.py` in and out, Pine shown in colour, and sending a signal to a backtest.

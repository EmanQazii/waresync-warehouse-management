# WareSync

Parallel and distributed order planning for a warehouse. C# (.NET 10), no external packages.

| File | Contents |
|---|---|
| `src/Model.cs` | Warehouse rules, routes, packing schedule, validity check |
| `src/Search.cs` | Zone search on several threads, quick repair |
| `src/Net.cs` | TCP connections and messages |
| `src/Node.cs` | Departments, coordinator, rounds, failover |
| `src/Pages.cs` | The result pages of the departments and of saved plans |
| `src/Store.cs` | Reads the data files, saves the plan and the department files |
| `src/Screen.cs`, `src/Ui.cs` | The screen, the menu, events and log files |
| `src/Story.cs` | Tells each event in one plain sentence |
| `import_instacart.py` | Makes the data files from the Instacart dataset |
| `plot.py` | Graph of the last `compare` run |

## Data

The warehouse starts from three CSV files in `data`: `items.csv`, `orders.csv` and `order_items.csv`.
Without that folder the orders are generated from the seed in `cluster.json`. More > Technical details shows which one is used.

1. Sign in to Kaggle, accept the terms and download the zip of `instacart-market-basket-analysis`.
2. Extract it to `data/instacart` and run `python import_instacart.py data/instacart` (needs `pip install pandas numpy`).

Only the laptop that starts the warehouse needs `data` (normally laptop 2). The others receive it over the network.

| From Instacart | Made up by the import script |
|---|---|
| Products of every order, names, categories, order numbers, hour of the order | Shelves, stock, deadlines, priorities |

Only the three CSV files and `source.txt` are used by WareSync. `data/instacart` is not needed on the other laptops.
The script takes 3,000 whole orders of 2 to 10 products that contain only the 2,000 best sellers.
**The Instacart terms forbid passing the data on and allow only non-commercial use.** `data` and `saved` are
in `.gitignore`: keep them out of GitHub. Each member should accept the terms on Kaggle.

## Saved files

Each laptop writes to `saved/laptopN`. `plan.json` is the whole plan, saved within about a second of a change.

Every start is a new run with the original orders. The plan of the run before goes to `saved/laptopN/history/<date and time>`,
together with the files of all six departments. **Start again** does the same without closing the program. **Saved plans** opens them.
To go on with the last plan instead, for example after a power cut, start all laptops with `--continue`.
A single laptop that restarts gets the running plan from the others.

| File | Written by the laptop that runs | Contents |
|---|---|---|
| `orders.csv` | Orders | Items, deadline, priority, normal or rush |
| `inventory.csv` | Inventory | Shelves, reserved units, stock left |
| `picking.csv` | Picking | Every item: picker, trip, order, shelf |
| `routing.csv` | Routing | Every trip: aisles, distance, start and end |
| `packing.csv` | Packing | Machine, waiting time, start, end, on time or late |
| `dispatch.csv` | Dispatch | Truck, leaving time, orders |

When a department moves, its file moves too. Close a file in Excel to let it update.

## Rehearse on one computer

    powershell -ExecutionPolicy Bypass -File rehearse.ps1

## Run on three laptops

1. Put all laptops on the same phone hotspot or router. Campus Wi-Fi often blocks laptops from each other.
2. Run `ipconfig` on each and write the three IPv4 addresses into `cluster.json`.
3. Run `powershell -ExecutionPolicy Bypass -File publish.ps1` and copy `dist` to each laptop. `cluster.json` must be identical everywhere.
4. On each laptop, once, in PowerShell as administrator:

       New-NetFirewallRule -DisplayName WareSync -Direction Inbound -Protocol TCP -LocalPort 5050 -Action Allow -RemoteAddress LocalSubnet

5. In `dist`, start `.\WareSync.exe 1`, `.\WareSync.exe 2` and `.\WareSync.exe 3`, one per laptop. Laptop 2 becomes the coordinator.

Turn off sleep and plug in the chargers. If laptops do not connect, test with `Test-NetConnection <address> -Port 5050`.
The key in `cluster.json` keeps strangers out, but messages are not encrypted: use a private network.

## The screen

| Line | Shows |
|---|---|
| NOW | What the system is doing, in one sentence, or what to press next |
| LAPTOPS | WORKING (searching), READY, LOST, and the departments that run on each laptop |
| WALKING, LATE | First plan -> plan now |
| SHIFT, ORDERS | The warehouse clock, and how far the orders are |
| PROBLEMS | Absent pickers and broken machines, only when there are any |
| WHAT HAPPENED | One plain sentence for each event |

**More > Technical details** shows the rounds, zones, plan version, votes and data sent. Esc goes back.

Everything, including each round, is saved in `logs/laptopN.log`. Start with `--plain` for scrolling text instead.
Ctrl+C does nothing on purpose. Use 0 to quit.

Each laptop sees only the actions of the departments that run on it. When a department moves, its actions move too.
A command from another laptop is refused, also by the coordinator.

Each laptop has its own numbers, starting from 1, and they never change. The numbers under More also work on the main screen:

| Laptop | Main screen | More |
|---|---|---|
| 1 | 1 rush orders, 2 race, 3 order status, 4 stock, 5 More | 6 disconnect, 7 worker, 8 slow worker, 9 technical details, 10 saved plans, 11 check, 12 help |
| 2 | 1 start search, 2 stop, 3 start or pause the shift, 4 and 5 pickers absent or back, 6 compare, 7 More | 8 start again, 9 picker trips, 10 routes, 11 change coordinator, 12 disconnect, 13 worker, 14 slow worker, 15 technical details, 16 saved plans, 17 check, 18 help |
| 3 | 1 break machines, 2 repair, 3 machines, 4 trucks, 5 More | 6 disconnect, 7 worker, 8 slow worker, 9 technical details, 10 saved plans, 11 check, 12 help |

0 is Quit. If a department moves to another laptop after a failure, its actions appear there under "Taken over" with higher numbers.

The show pages are tables. Scroll with the arrow keys, PgUp and PgDn, type a number to jump to it, and press Esc to go back.

## The shift

**Start the shift** starts the warehouse clock, and also the search. At the default speed, 30 warehouse seconds pass in one real second.
Every order moves through `waiting > picking > packing > packed > shipped`, and the search goes on improving the rest.

- A trip that has started is fixed, and so is an order whose packing has started. The coordinator rejects any change to them.
- A rush order can only join a trip that has not started yet, or gets a new trip.
- An absent picker finishes the current trip, and only the later trips go to others.
- Zone workers leave out the trips that could start before their answer is merged.
- The clock is part of the plan. If the coordinator is lost, the next one goes on from the same time. Without a majority it stands still.
- After a restart of all laptops with `--continue` the shift is paused.

Technical details shows two numbers. **Plan version** goes up when the work changes: routes, orders, pickers or machines.
**Clock updates** goes up every second while the shift runs.

`compare` needs a plan without started trips: use it before the shift, or after Start again.

## Demonstration

| Step | On | Menu | What it shows |
|---|---|---|---|
| 1 | any | (look at LAPTOPS) | Which department runs where |
| 2 | 2 | 6 Compare speed | One thread, one laptop, all laptops, from the same start |
| 3 | 2 | 1 Start search | Zones searched on three laptops, merged each round |
| 4 | 1 | 1 Send rush orders | Orders -> Inventory -> Picking -> Packing across laptops |
| 5 | 1 | 2 Race for last unit | Three laptops want the last unit, only one gets it |
| 6 | 2 | 4 Pickers go absent, then 5 | Plan repaired, outdated worker results dropped |
| 7 | 3 | 1 Break machines, 4 Show trucks, 2 Repair | Packing moves the orders to other machines |
| 8 | 2 | 3 Start the shift | Planning goes on while orders are picked, packed and shipped |
| 9 | 3 | 7 Stop the worker, then 7 again | Zone moves, departments stay |
| 10 | 1 | 8 Make worker slow, then 8 again | Late answer refused |
| 11 | 3 | Wi-Fi off, then on | Packing and Dispatch move, then return |
| 12 | 2 | Wi-Fi off, then on | A new coordinator is elected and gets the search menu |
| 13 | the new coordinator | 26 Change coordinator, then 2 | Laptop 2 is the coordinator again |
| 14 | all | Check the plan | Same version everywhere, plan valid |

The search stops when the plan settles. Start it again before steps 9 to 12 so that work is in progress.
If laptop 2 is the hotspot, use 12 Disconnect for step 12 instead of turning Wi-Fi off.

## How it works

**Communication.** Every pair of laptops keeps one TCP connection. A message is a 4-byte length and JSON.
Heartbeats go out every 0.3 s; 2.5 s of silence means the laptop is lost.

| Message | From -> to |
|---|---|
| `beat` | everyone -> everyone |
| `order`, `reserve`, `plan` | customer -> Orders -> Inventory -> Picking |
| `task`, `result` | Picking -> zone worker -> Picking |
| `packing`, `routing` | Picking -> departments, to check a merged plan |
| `commit`, `full` | Picking -> everyone: the change, or a whole copy after a gap |
| `vote` | a laptop that wants to become coordinator |

**A lost laptop.** Every laptop holds a copy of all department data, because each change is sent to all and
counts as committed only when two of three have it. So a department moves without copying anything: the
coordinator names a new owner and raises the ownership number, and requests with an old number are refused.
When the laptop is back for 4 s, its departments return.

**A lost coordinator.** The remaining two vote. Only a laptop with the newest plan can win. The old coordinator
steps down when it returns. A laptop that is alone never accepts changes, so two different plans cannot exist.

**Conflicts.**

| Conflict | Solution |
|---|---|
| Two workers change the same picker | Impossible: zones do not share pickers |
| A packing machine breaks | Its orders move to the other machines, and the plan is searched again if orders become late |
| Two zones want the same packing machine | Packing decides: priority first, others move to the machine free soonest |
| Two laptops order the last unit | Inventory is the only writer of stock and reserves one request at a time |
| The plan changed while a worker searched | Parts that touch changed pickers are dropped |
| A lost answer makes a laptop resend an order | The request id is remembered, so it is booked once |
| Late result of a replaced worker | Its task id is closed, so it is refused |

**Small changes.** One or two rush orders do not start the full search. The order goes to the cheapest place, then
only the changed pickers and the helpers who finish earliest (at least 12 pickers) are searched for a few short rounds.
If more than a quarter of the pickers changed, the whole plan is searched.

## Limits

- If two laptops are lost together the plan freezes. If all stop at the same moment, the last second may be missing.
- Packing and Routing check the whole plan after every change, also after a small one. This is calculation, not search.
- `worker off` pauses the zone worker inside the WareSync process. The worker is not a separate program.
- The shift is simulated: every trip and every packing job takes exactly its planned time.

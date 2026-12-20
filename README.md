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
| `import_instacart.py` | Makes the data files from the Instacart dataset |
| `plot.py` | Graph of the last `compare` run |

## Data

The warehouse starts from three CSV files in `data`: `items.csv`, `orders.csv` and `order_items.csv`.
Without that folder the orders are generated from the seed in `cluster.json`. The PLAN section shows which one is used.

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
together with the files of all six departments. Menu 14 does the same without closing the program. Menu 20 opens these plans.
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

| Section | Shows |
|---|---|
| Top bar | This laptop, and whether it is the coordinator or cut off |
| LAPTOPS | Who is online, worker state, which departments run where |
| PLAN | Search state, walking and late orders compared with the starting plan |
| WORKING ON THIS LAPTOP | The latest line of every department here and of the zone worker |
| EVENTS | Important events, grouped under a title |
| MENU | Type a number and press Enter. Esc cancels |

Everything, including each round, is saved in `logs/laptopN.log`. Start with `--plain` for scrolling text instead.
Ctrl+C does nothing on purpose. Use 0 to quit.

Each laptop sees only the actions of the departments that run on it. When a department moves, its actions move too.
A command from another laptop is refused, also by the coordinator.

| Department | Actions |
|---|---|
| Picking (coordinator) | 1 Start, 2 stop, 3 compare, 14 start again, 6 and 7 pickers absent or back, 11 change coordinator, 18 start or pause the shift, 23 show picker trips |
| Orders | 4 Rush orders, 5 race for the last unit, 21 show order status |
| Inventory | 22 Show stock |
| Routing | 24 Show routes |
| Packing | 15 Break machines, 16 repair machines, 25 show machines |
| Dispatch | 17 Show trucks |
| Every laptop | 8 and 9 its own worker, 10 disconnect, 20 saved plans, 12 check the plan, 13 help, 0 quit |

The show pages are tables. Scroll with the arrow keys, PgUp and PgDn, type a number to jump to it, and press Esc to go back.

## The shift

Menu 18 starts the warehouse clock. At the default speed, 30 warehouse seconds pass in one real second.
Every order moves through `waiting > picking > packing > packed > shipped`, and the search goes on improving the rest.

- A trip that has started is fixed, and so is an order whose packing has started. The coordinator rejects any change to them.
- A rush order can only join a trip that has not started yet, or gets a new trip.
- An absent picker finishes the current trip, and only the later trips go to others.
- Zone workers leave out the trips that could start before their answer is merged.
- The clock is part of the plan. If the coordinator is lost, the next one goes on from the same time. Without a majority it stands still.
- After a restart of all laptops with `--continue` the shift is paused.

The screen shows two numbers. **Plan version** goes up when the work changes: routes, orders, pickers or machines.
**Clock updates** goes up every second while the shift runs.

`compare` needs a plan without started trips: use it before the shift, or after 14 Start again.

## Demonstration

| Step | Menu | On | What it shows |
|---|---|---|---|
| 1 | (look at LAPTOPS) | any | Which department runs where |
| 2 | 3 Compare speed | 2 | One thread, one laptop, all laptops, from the same start |
| 3 | 1 Start search | 2 | Zones searched on three laptops, merged each round |
| 4 | 4 Send rush orders | 1 | Orders -> Inventory -> Picking -> Packing across laptops |
| 5 | 5 Race for the last unit | 1 | Three laptops want the last unit, only one gets it |
| 6 | 6 Pickers go absent | 2 | Plan repaired, outdated worker results dropped |
| 6b | 15 Break machines, 17 Show trucks, 16 Repair | 3 | Packing moves the orders to other machines |
| 6c | 18 Start the shift | 2 | Planning goes on while orders are picked, packed and shipped |
| 7 | 8 Stop the worker, then 8 again | 3 | Zone moves, departments stay |
| 8 | 9 Make the worker slow, then 9 again | 1 | Late answer refused |
| 9 | Wi-Fi off, then on | 3 | Packing and Dispatch move, then return |
| 10 | Wi-Fi off, then on | 2 | A new coordinator is elected and gets the search menu |
| 11 | 11 Change coordinator, 2 | the new coordinator | Laptop 2 is the coordinator again |
| 12 | 12 Check the plan | all | Same version everywhere, plan valid |

The search stops when the plan settles. Choose 1 before steps 7 to 10 so that work is in progress.
If laptop 2 is the hotspot, use menu 10 for step 10 instead of turning Wi-Fi off.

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

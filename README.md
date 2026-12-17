# WareSync

Parallel and distributed order planning for a warehouse. C# (.NET 10), no external packages.

| File | Contents |
|---|---|
| `src/Model.cs` | Warehouse rules, routes, packing schedule, validity check |
| `src/Search.cs` | Zone search on several threads, quick repair |
| `src/Net.cs` | TCP connections and messages |
| `src/Node.cs` | Departments, coordinator, rounds, failover |
| `src/Screen.cs`, `src/Ui.cs` | The screen, the menu, events and log files |
| `plot.py` | Graph of the last `compare` run |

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

## Demonstration

| Step | Menu | On | What it shows |
|---|---|---|---|
| 1 | (look at LAPTOPS) | any | Which department runs where |
| 2 | 3 Compare speed | 2 | One thread, one laptop, all laptops, from the same start |
| 3 | 1 Start search | any | Zones searched on three laptops, merged each round |
| 4 | 4 Send rush orders | 1 | Orders -> Inventory -> Picking -> Packing across laptops |
| 5 | 5 Race for the last unit | any | Three laptops want the last unit, only one gets it |
| 6 | 6 Pickers go absent | any | Plan repaired, outdated worker results dropped |
| 7 | 8 Stop the worker, then 8 again | 3 | Zone moves, departments stay |
| 8 | 9 Make the worker slow, then 9 again | 1 | Late answer refused |
| 9 | Wi-Fi off, then on | 3 | Packing and Dispatch move, then return |
| 10 | Wi-Fi off, then on | 2 | A new coordinator is elected |
| 11 | 11 Change coordinator, 2 | any | Laptop 2 is the coordinator again |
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
| Two zones want the same packing machine | Packing decides: priority first, others move to the machine free soonest |
| Two laptops order the last unit | Inventory is the only writer of stock and reserves one request at a time |
| The plan changed while a worker searched | Parts that touch changed pickers are dropped |
| A lost answer makes a laptop resend an order | The request id is remembered, so it is booked once |
| Late result of a replaced worker | Its task id is closed, so it is refused |

## Limits

- Data is kept in memory. If two laptops are lost together the plan freezes; if all stop, it is gone.
- `worker off` pauses the zone worker inside the WareSync process. The worker is not a separate program.
- The plan is simulated: pickers do not move in real time.

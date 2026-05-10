### **Core Global Variables**

* gameState: Enum (Pre-Pitch, Pitching, In-Play, Play-Dead)  
* puckLastTouchedBy: Player\_ID  
* puckHitAirborne: Boolean  
* strikes: Integer (0-3)  
* outs: Integer (0-3)  
* bases: Array \[1st, 2nd, 3rd\] storing Player\_IDs  
* forcedRunners: Array storing Player\_IDs

### ---

**State 1: Pitching**

**Active Triggers:** Pitcher stick collides with puck. puckLastTouchedBy \= Pitcher.

| Event | Condition | Consequence |
| :---- | :---- | :---- |
| **Strike (Swinging)** | Batter swings (input) AND Puck passes batter without collision. | strikes \+1. Reset to Pre-Pitch. |
| **Strike (Looking)** | Puck passes through Home Plate trigger volume AND Batter does not swing. | strikes \+1. Reset to Pre-Pitch. |
| **Ball** | Puck misses Home Plate trigger volume AND Batter does not swing. | Reset to Pre-Pitch. (Track balls if you want walks). |
| **Hit** | Puck collides with Batter's stick. | puckLastTouchedBy \= Batter. Proceed to **Hit Resolution**. |
| **Strikeout** | strikes \== 3\. | outs \+1. Reset strikes to 0\. Reset to Pre-Pitch. |

### ---

**State 2: Hit Resolution**

**Active Triggers:** Evaluates immediately after Batter hits the puck.

| Event | Condition | Consequence |
| :---- | :---- | :---- |
| **Foul Ball** | Puck stops OR crosses boundary in Foul Territory before passing 1st/3rd base. | Play Dead. strikes \+1 (unless strikes \== 2). Reset to Pre-Pitch. |
| **Fair Ball** | Puck lands or passes 1st/3rd base in Fair Territory. | Batter becomes Runner. Update forcedRunners. Change gameState to **In-Play**. |

### ---

**State 3: In-Play (Continuous Logic)**

**Active Triggers:** Engine constantly checks these collision events while the play is live.

| Event | Condition | Consequence |
| :---- | :---- | :---- |
| **Flyout** | Puck.Z \> GroundThreshold AND Puck collides with Defender Stick AND puckHitAirborne \== True AND puckLastTouchedBy \== Batter. | Batter is Out. outs \+1. Change gameState to **Play-Dead**. |
| **Ground Rule Double** | Puck.Z hits ground THEN Puck enters HomeRun volume. | Play Dead. All active runners \+ batter advance exactly two bases. |
| **Home Run** | Puck enters HomeRun volume AND Puck.Z never hit ground. | Play Dead. Add 1 run for every runner on base \+ batter. Clear bases. |
| **Force Out** | Puck enters Base Trigger Volume AND puckLastTouchedBy \== Defender AND A forcedRunner is targeting that base. | Targeted Runner is Out. outs \+1. Remove runner from forcedRunners. |
| **Tag Out** | Puck collides with Runner's hitbox AND puckLastTouchedBy \== Defender AND Runner is NOT inside a Base Trigger Volume. | Tagged Runner is Out. outs \+1. |
| **Interference** | Puck collides with Runner's hitbox AND puckLastTouchedBy \== Batter. | Runner is Out. outs \+1. Change gameState to **Play-Dead**. |
| **Safe Base** | Runner enters Base Trigger Volume BEFORE a Force Out or Tag Out occurs. | Runner is Safe. Update bases array. |
| **Run Scored** | Runner safely enters Home Plate Trigger Volume. | Add 1 Run. Remove player from bases. |

### ---

**State 4: Play-Dead Resolution**

**Active Triggers:** A final out is made, or all runners stop attempting to advance, or a specific play-dead event (foul, home run) occurs.

| Event | Condition | Consequence |
| :---- | :---- | :---- |
| **Inning Over** | outs \== 3\. | Clear bases. Reset outs and strikes to 0\. Swap offensive/defensive teams. Reset to Pre-Pitch. |
| **Reset for Next Batter** | outs \< 3 AND Play naturally concludes. | Keep bases state. Reset strikes to 0\. Reset gameState to Pre-Pitch. |
| **Tag-Up Requirement** | A Flyout occurs. | All runners must return to their starting Base Trigger Volume before advancing. If Tagged Out or Forced Out at their starting base before returning, outs \+1. |

---

How are you handling the physical transition between the batter finishing their swing and dropping the stick to become a base runner?
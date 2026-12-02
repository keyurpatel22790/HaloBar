# HaloBar skins

HaloBar desktop widgets can be drawn from **skins**: text files that describe what to measure
(time, weather, music, CPU…) and how to draw it (text, shapes, images, rings, graphs). Skins come in
**suites**, are shared as **.hbskin** files, and update live while you edit them.

HaloBar ships with three original suites — **Aurora**, **Mono** and **Studio** (17 skins). They
install into `%AppData%\HaloBar\Skins\Suites` and appear in the widget gallery (Home → edit → Skins).

## A suite

```
Skins\Suites\MySuite\
  suite.ini            name, author, version, description, license
  Assets\
    Variables.inc      colours and fonts every skin in the suite shares
    Fonts\             .ttf/.otf files the suite brings (only ones you may share)
    *.png              images
  Clock\Clock.ini      one folder per skin
  Date\Date.ini
```

`suite.ini`:

```ini
[Suite]
Name=MySuite
Author=Your name
Version=1
Description=What the suite looks like.
License=Who may use it, and the fonts' licences.
```

**Share** a suite from the gallery (open the suite, click *Share as file*): it becomes
`MySuite.hbskin` on your Desktop. **Install** one by dropping the .hbskin into `%AppData%\HaloBar\Skins`.

## A skin

```ini
[HaloBar]
Update=1000                 ; how often to update, in milliseconds

[Metadata]
Name=Clock
Author=Your name
Information=A one-line description.

[Variables]
@Include=#@#Variables.inc   ; #@# is the suite's Assets folder
Big=48

[MeasureTime]
Measure=Time
Format=%H:%M

[MeterTime]
Meter=String
MeasureName=MeasureTime
FontFace=#Font#
FontSize=#Big#
FontColor=255,255,255
X=0
Y=0
```

Sections that have `Measure=` are data; sections with `Meter=` are drawn, in order, top to bottom.
Anything else is a style other sections can borrow with `MeterStyle=StyleA | StyleB`.

### Values

| Write | Means |
|---|---|
| `#Name#` | a variable from `[Variables]` or an included file |
| `(340*#Scale#)` | a formula: `+ - * / % **`, comparisons, `a ? b : c`, `Round Floor Ceil Trunc Abs Min Max Clamp Sqrt Sin Cos Tan Atan Rad Deg PI` |
| `[MeasureName]` | a measure's text; `[MeasureName:]` its number, `[MeasureName:%]` its percent, `[MeasureName:1]` with 1 decimal |
| `[MeterName:W]` | a meter's X, Y, W or H |
| `X=10R` / `Y=4r` | relative to the meter before: `r` from its position, `R` from its far edge |
| `255,140,190` or `FF8CBE` | a colour; add a 4th number or 2 hex digits for opacity |

### Measures

| Measure | Options | Gives |
|---|---|---|
| `Time` | `Format` (strftime: `%A %d %B %Y %H %M %S %p`, `%#d` drops the zero), `TimeZone` | the time as text; its number for `%H` etc. |
| `Weather` | `Type` = Temperature, High, Low, Condition, Code, IsDay, Place, Unit, Sunrise, Sunset, UV | HaloBar's forecast for your city |
| `Media` | `Type` = Title, Artist, App, Cover, Position, Duration, Progress, State | what's playing (State: 0 none, 1 playing, 2 paused) |
| `CPU`, `GPU` | | use, 0–100 |
| `RAM` | | bytes used (percent of total with `:%` or `Percentual=1`) |
| `Disk` | `Drive=C:` | bytes used |
| `Network` | `Type` = Down, Up, Total | bytes per second |
| `Battery` | `Type` = Percent, Charging, PluggedIn, TimeLeft | |
| `Volume` | `Type` = Level (0–100) or Muted | |
| `CPUTemp`, `GPUTemp` | | °C where the PC reports it |
| `Audio` | `Band=N` (optional) | a live sound level 0–1, for visualizers |
| `Calendar` | `Cell` 1–42, `Type` = Day (default), Header, TodayCell, `FirstDay` | a month grid (see Studio · Month) |
| `Calc` | `Formula` (may use other measures by name, and `Counter`) | a number |
| `String` | `String` | fixed text |
| `Uptime`, `Loop`, `Registry`, `FreeDiskSpace`, `PhysicalMemory`, `NetIn`, `NetOut` | standard skin measures | |

Every measure can have `MinValue`/`MaxValue`, `Substitute="from":"to",…` (with `RegExpSubstitute=1`
for patterns), `UpdateDivider`, and actions: `IfCondition=… IfTrueAction=… IfFalseAction=…`,
`IfMatch`, `OnChangeAction`.

### Meters

| Meter | Key options |
|---|---|
| `String` | `MeasureName`, `MeasureName2`… shown as `%1 %2` in `Text`; `FontFace`, `FontSize` (points), `FontWeight` (100–900), `FontColor`, `StringAlign` (Left/Center/Right + Top/Center/Bottom), `StringCase`, `ClipString`, `W`, `NumOfDecimals`, `AutoScale`, `Percentual`, `Prefix`, `Postfix`, `StringEffect` (Shadow/Border), `InlineSetting=CharacterSpacing \| 4 \| 4`, `InlineSetting=GradientColor \| angle \| colour ; 0 \| colour ; 1` |
| `Shape` | `Shape`, `Shape2`…: `Rectangle x,y,w,h,radius`, `Ellipse cx,cy,r`, `Line x1,y1,x2,y2`, `Arc x1,y1,x2,y2,degrees`, `Path Name` — then `\| Fill Color …`, `\| Fill LinearGradient Name`, `\| Stroke Color …`, `\| StrokeWidth n`, `\| StrokeStartCap Round`, `\| Rotate deg`, `\| Offset x,y` |
| `Image` | `ImageName` (or `MeasureName` = a Media Cover), `W`, `H`, `PreserveAspectRatio` (1 fit, 2 fill), `Radius` (rounded corners), `ImageAlpha`, `ImageTint` |
| `WeatherIcon` | `MeasureName` (Weather Type=Code), `MeasureName2` (IsDay), `Style` = Fill or Line, `Color`, `Color2` (sun), `Color3` (rain/snow), `LineWidth` |
| `Roundline` | a ring or a clock hand: `StartAngle`, `RotationAngle` (radians), `LineStart`, `LineLength`, `LineWidth`, `Solid=1`, `ValueRemainder` (43200 for an hour hand) |
| `Bar`, `Line`, `Histogram`, `Rotator`, `Button`, `Bitmap` | standard skin meters |

All meters take `X`, `Y`, `W`, `H`, `Hidden`, `Padding`, `SolidColor`, `Group`, and mouse actions:
`LeftMouseUpAction`, `MouseOverAction`, `MouseLeaveAction`.

### Actions

Actions are written `[!Action args][!Another]`:

| Action | Does |
|---|---|
| `!Media PlayPause` / `Play` / `Pause` / `Next` / `Previous` / `SetPosition $MouseX:%$` | controls what's playing |
| `!Volume Mute` / `Up` / `Down` / `Set 40` | system volume |
| `!Open "https://…"` (or `["…"]`) | opens a link, folder or file |
| `!ShowMeter`, `!HideMeter`, `!ToggleMeter` (and `…Group`) | shows or hides meters |
| `!SetOption Section Key "Value"` | changes an option until the skin reloads |
| `!SetVariable Name "Value"` | changes a variable |
| `!WriteKeyValue Variables Key "Value" "#@#Variables.inc"` | saves a setting (only inside the skins folders) |
| `!Refresh Suite` | reloads a suite's skins |
| `!ActivateConfig`, `!DeactivateConfig`, `!ToggleConfig` | puts another skin of the suite on the desktop, or removes it |

Programs that come inside a skin package are never started.

## Fonts and sharing

Name any font installed in Windows (`Segoe UI Variable Display`, `Bahnschrift Light`, `Georgia`,
`Sitka`, `Candara`, `Corbel`, `Cascadia Code`…; style words like *Light* or *SemiBold Condensed*
pick the weight and width), or put font files in the suite's `Assets\Fonts`. When you share a suite,
only include fonts and images whose licence allows it (fonts from Google Fonts under the SIL Open Font
Licence are a safe choice) and say so in `suite.ini`.

## Lua scripts

A skin can run a Lua script for things formulas can't do (a visualizer's wave, say):

```ini
[MeasureScript]
Measure=Script
ScriptFile=#@#Scripts\Wave.lua
```

The script's `Initialize()` runs once and `Update()` on every update; what `Update()` returns becomes
the measure's value or text. Scripts can use `SKIN:GetMeasure`, `SKIN:GetMeter`, `SKIN:GetVariable`,
`SKIN:Bang`, `SKIN:ReplaceVariables`, `SKIN:ParseFormula` and `SELF:GetOption`. They run in a sandbox:
no files, no programs, no loading other code.

## Other skin packages

A `.rmskin` package you have the right to use can be dropped into the Skins folder too: it installs
as a suite in the Widgets window (in `Skins\Imported`). HaloBar never includes such packages itself.
Their Lua scripts run in the sandbox; plugin DLLs never load, and the common ones (now playing, web
data, system info, power, recycle bin, audio level) are answered by HaloBar.

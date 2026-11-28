#!/usr/bin/env python3
# Lab job M-5 (design/lab-test-plan.md): MFM auto-recovery with two filament errors on the CHX 350, for ST1/ST2 of
# design/open-findings.md (DSF #272). Stage 4: Tim uploads or checks the job on the machine and starts it himself.
#
#   python3 src/LabPrinterTests/mfm-recovery-job.py > lab_mfm-auto-recovery-test_Z150.gcode
#
# The job runs start.g, but not print_start or print/prepare.g, so it never homes, levels or primes on the bed and
# works with a part left on the bed. Every move of the job is G53 at TEST_Z; the CHX recovery macros only go higher.
# The errors are raised with M957 (wiki Gcodes.md "M957: Raise event"): first a plain P=4, then the form of the
# daemon.g net-feed watchdog (N359/N360). An M400 before each M957 puts the pause point after it, else the rewind
# would raise the error again after the resume and filament-error.g would stay paused after the second relapse (N129).
# Coordinates are literal after the guards, so nothing after a pause point depends on local variables.
import sys

TEST_Z = 150.0          # machine Z of all job moves; pause.g lifts +200 below Z 200 (pause.g N14-N16)
X0, X1 = 800.0, 840.0   # test square, machine coordinates (X 0..880)
Y0, Y1 = 20.0, 60.0     # (Y 0..422), near the park corner X max-5 / Y min of pause.g N22
E_PER_MM = 0.03         # mm of 2.85 filament per mm of travel: 0.19 mm^2, ~5.7 mm^3/s at 30 mm/s
F_PRINT = 1800          # 30 mm/s -> 0.9 mm/s filament, 3 mm watchdog window > 3 s (daemon.g N352)
TEMP, STANDBY = 220, 160  # filaments/PLA NX2 matt/temps.g

out = []
w = out.append


def squares(n, label):
    e = round((X1 - X0) * E_PER_MM, 4)
    w(f"; --- {label}: {n} squares, {round(n * 4 * e, 1)} mm filament")
    for i in range(n):
        w(f"G53 G1 X{X1:.1f} Y{Y0:.1f} E{e} F{F_PRINT}")
        w(f"G53 G1 X{X1:.1f} Y{Y1:.1f} E{e}")
        w(f"G53 G1 X{X0:.1f} Y{Y1:.1f} E{e}")
        w(f"G53 G1 X{X0:.1f} Y{Y0:.1f} E{e}")


w("; LAB TEST - MFM auto-recovery with two filament errors, DSF 3.7.1-rc.1+mp.2 (PR #272: ST1 M24+M99, ST2 pause during the resume wait)")
w("; Runs start.g, but NOT print_start / print/prepare.g: no G28, no G32, no G29, no prime line on the bed, no bed heating.")
w(f"; Every move of this file is at machine Z {TEST_Z:.0f} in X {X0:.0f}..{X1:.0f} Y {Y0:.0f}..{Y1:.0f}; the filament falls onto the bed below.")
w("; Recovery path (CHX macros): filament-error.g M25 -> pause.g retract 12.5, Z +200 (Z<200) = 350, park X max-5 Y min U max ->")
w(";   mfm-recovery.g X min, 40 mm purge, nozzle-cleaner (Z +45 = 395, wipe X 6..100 Y 120..220) -> filament-error.g M24 + M99 ->")
w(f";   resume.g back over the pause point, Z {TEST_Z + 2.5:.1f}, Z {TEST_Z:.0f}. Job end: print_end + stop.g -> finish.g Z max-1, park.")
w("; Error 1: plain MFM P=4 (as the MFM at 23:37 on 2026-11-27). Error 2: daemon.g watchdog form, bypasses the suppression window.")
w("; Pass: both recoveries resume on their own and the job ends with \"lab mfm test: job end reached\" (mp.1: the job stays paused after error 1).")
w("")
w("M106 S0")
w("M106 P2 S0")
w(f"M568 P0 R{STANDBY} S{TEMP} A2       ; T0 temperatures (slicer start code, without the bed)")
w("M83")
w("G90")
w("")
w("; --- replaces print_start / print/prepare.g: guards only, never home or level")
w('if move.axes[0].homed == false || move.axes[1].homed == false || move.axes[2].homed == false || move.axes[3].homed == false')
w('  abort "lab mfm test: not all axes are homed - this job never homes, home first"')
w('if ("" ^ global.machine_mode) != "automatic"')
w('  abort "lab mfm test: machine is not in automatic mode"')
w('if ("" ^ global.door_left_switch_checked) != "1431655765" || ("" ^ global.door_right_switch_checked) != "1431655765"')
w('  abort "lab mfm test: door switches not checked"')
w('if global.mfm_ignore_events || global.mfm_recovery_resume_time != 0')
w('  abort "lab mfm test: MFM state of an earlier job is still set (mfm_ignore_events / mfm_recovery_resume_time)"')
w("M107")
w("T0                                ; tpre0.g/tpost0.g: door check, M703 PLA NX2 matt, calibration files, M116 P0")
w("M83")
w("G90")
w('if state.currentTool != 0 || heat.heaters[tools[0].heaters[0]].current < ' + str(TEMP - 10))
w('  abort "lab mfm test: T0 not selected or not hot"')
w("")
w(f"; --- to the test position: up to Z {TEST_Z:.0f} first if lower, XY at that height, then down to Z {TEST_Z:.0f}")
w(f"if move.axes[2].machinePosition < {TEST_Z:.0f}")
w(f"  G53 G1 Z{TEST_Z:.1f} F1800")
w(f"G53 G1 X{X0:.1f} Y{Y0:.1f} F18000")
w(f"G53 G1 Z{TEST_Z:.1f} F1800")
w("M400")
w('echo "lab mfm test: at the test position, purging 10 mm in the air"')
w("G1 E10 F60                       ; 1 mm/s, as mfm-recovery.g N38")
w("M106 S0.5")
w("")
squares(5, "part A, MFM calibrates (10 mm) and compares")
w("M400                              ; all moves before the error done, so the pause point lies after the M957 and a rewind never raises it again")
w('echo "lab mfm test: raising filament error 1 (MFM P=4)"')
w('M957 E"filament_error" D0 B20 P4')
squares(6, "part B, the pause of error 1 hits in here")
w("M400")
w('echo "lab mfm test: part B done - recovery 1 resumed the job"')
squares(4, "part C")
w("M400                              ; see error 1")
w('echo "lab mfm test: raising filament error 2 (watchdog form, daemon.g N359/N360)"')
w("set global.mfm_feed_stall = 0")
w('M957 E"filament_error" D0 B20 P4')
squares(6, "part D, the pause of error 2 hits in here")
w("M400")
w('echo "lab mfm test: part D done - recovery 2 resumed the job"')
squares(2, "part E")
w("M400")
w('echo "lab mfm test: job end reached"')
w("")
w("; --- slicer end code")
w("G10")
w("M106 S0")
w("M106 P2 S0")
w("G90")
w('M98 P"0:/sys/meltingplot/print_end"')

sys.stdout.write("\n".join(out) + "\n")

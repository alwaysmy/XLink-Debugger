# Generic Vivado ILA + VIO Heavy Stress Test
# Usage:
#   vivado -mode batch -nojournal -nolog -source tests/vivado_ila_stress.tcl \
#     -tclargs <sn_pattern> <device_glob> <bitfile> <ltxfile> <freq_hz> <rounds> [program_flag]
#
# Example:
#   vivado -mode batch -nojournal -nolog -source tests/vivado_ila_stress.tcl \
#     -tclargs 19E80D xc7a35t* bench/a7_ila_vio/output/top.bit bench/a7_ila_vio/output/top.ltx 30000000 30 1

if {[llength $argv] < 6} {
    puts "Usage: vivado_ila_stress.tcl <sn_pattern> <device_glob> <bitfile> <ltxfile> <freq_hz> <rounds> \[program_flag=1\]"
    exit 1
}

set sn_pat   [lindex $argv 0]
set dev_glob [lindex $argv 1]
set bitfile  [file normalize [lindex $argv 2]]
set ltxfile  [file normalize [lindex $argv 3]]
set freq_hz  [lindex $argv 4]
set rounds   [lindex $argv 5]
set do_prog  1
if {[llength $argv] >= 7} {
    set do_prog [lindex $argv 6]
}

open_hw_manager
connect_hw_server -url localhost:3121

set target ""
foreach t [get_hw_targets] {
    if {[string match "*${sn_pat}*" $t]} {
        set target $t
        break
    }
}
if {$target eq ""} {
    puts "ERROR: Target matching *${sn_pat}* not found! Available: [get_hw_targets]"
    exit 1
}
puts "=== ILA STRESS TARGET: $target | req_freq=${freq_hz} Hz | rounds=${rounds} ==="
current_hw_target $target
open_hw_target
set_property PARAM.FREQUENCY $freq_hz $target
puts "  Active PARAM.FREQUENCY = [get_property PARAM.FREQUENCY $target]"

set fpga [get_hw_devices $dev_glob]
if {$fpga eq ""} {
    puts "ERROR: Device matching $dev_glob not found! Available: [get_hw_devices]"
    exit 1
}
current_hw_device $fpga
set_property PROGRAM.FILE $bitfile $fpga
set_property PROBES.FILE  $ltxfile $fpga
set_property FULL_PROBES.FILE $ltxfile $fpga

if {$do_prog} {
    set t0 [clock milliseconds]
    program_hw_devices $fpga
    set t1 [clock milliseconds]
    refresh_hw_device $fpga
    set done [get_property REGISTER.CONFIG_STATUS.BIT14_DONE_PIN $fpga]
    set crc  [get_property REGISTER.CONFIG_STATUS.BIT00_CRC_ERROR $fpga]
    puts "  Programmed in [expr {$t1 - $t0}] ms | DONE=$done CRC_ERR=$crc"
    if {$done != 1 || $crc != 0} {
        puts "ERROR: Program verification failed (DONE=$done CRC_ERR=$crc)"
        exit 1
    }
} else {
    refresh_hw_device $fpga
}

set vio [get_hw_vios]
set ila [get_hw_ilas]
if {$vio eq "" || $ila eq ""} {
    puts "ERROR: Missing VIO ($vio) or ILA ($ila)!"
    exit 1
}
set p_out [get_hw_probes -of_objects $vio vio_out]
set p_in_check [get_hw_probes -of_objects $vio vio_out_2]
if {$p_in_check eq ""} {
    set p_in_check [get_hw_probes -of_objects $vio -filter {NAME =~ "*vio_out*"} ]
}
puts "  VIO=$vio | ILA=$ila | p_out=$p_out"

set csv_out [file join [file dirname $bitfile] "ila_stress_tmp.csv"]
set patterns {a5 3c f0 5a 11 22 44 88 c3 7e 0f 96 e1 55 aa 69}

set total_samples 0
set total_bytes 0
set err_rounds 0
set t_start [clock milliseconds]

for {set r 0} {$r < $rounds} {incr r} {
    set val [lindex $patterns [expr {$r % [llength $patterns]}]]
    set_property OUTPUT_VALUE $val $p_out
    commit_hw_vio $p_out
    refresh_hw_vio $vio
    if {$p_in_check ne ""} {
        set rb [string tolower [get_property INPUT_VALUE $p_in_check]]
        if {$rb ne $val} {
            puts "ERROR: Round $r VIO mismatch: expected 0x$val got 0x$rb"
            incr err_rounds
            break
        }
    }

    run_hw_ila $ila -trigger_now
    wait_on_hw_ila $ila
    set data [upload_hw_ila_data $ila]
    write_hw_ila_data -csv_file -force $csv_out $data

    set fsize [file size $csv_out]
    incr total_bytes $fsize

    # Verify captured waveform integrity: monotonic cnt, exact ~cnt (if present), exact vio_out
    set fh [open $csv_out r]
    set hdr [gets $fh]
    set radix_line [gets $fh]
    set cols [split $hdr ","]
    set idx_cnt -1
    set idx_inv -1
    set idx_vio -1
    for {set c 0} {$c < [llength $cols]} {incr c} {
        set cname [string trim [lindex $cols $c]]
        if {[string match "*cnt_inv*" $cname]} {
            set idx_inv $c
        } elseif {[string match "*cnt*" $cname]} {
            set idx_cnt $c
        } elseif {[string match "*vio_out*" $cname]} {
            set idx_vio $c
        }
    }
    set rows 0
    set prev_cnt -1
    set row_errs 0
    while {[gets $fh line] >= 0} {
        if {$line eq ""} { continue }
        set fields [split $line ","]
        incr rows
        if {$idx_cnt >= 0} {
            scan [string trim [lindex $fields $idx_cnt]] "%lx" cur_cnt
            set cur_cnt [expr {$cur_cnt & 0xFFFFFFFF}]
            if {$prev_cnt >= 0} {
                set exp_cnt [expr {($prev_cnt + 1) & 0xFFFFFFFF}]
                if {$cur_cnt != $exp_cnt} {
                    if {$row_errs < 3} {
                        puts "ERROR: Round $r row $rows cnt discontinuity: prev=0x[format %08x $prev_cnt] cur=0x[format %08x $cur_cnt]"
                    }
                    incr row_errs
                }
            }
            if {$idx_inv >= 0} {
                scan [string trim [lindex $fields $idx_inv]] "%lx" cur_inv
                set cur_inv [expr {$cur_inv & 0xFFFFFFFF}]
                set exp_inv [expr {(~$cur_cnt) & 0xFFFFFFFF}]
                if {$cur_inv != $exp_inv} {
                    if {$row_errs < 3} {
                        puts "ERROR: Round $r row $rows cnt_inv mismatch: cnt=0x[format %08x $cur_cnt] inv=0x[format %08x $cur_inv]"
                    }
                    incr row_errs
                }
            }
            set prev_cnt $cur_cnt
        }
        if {$idx_vio >= 0} {
            set cur_vio [string tolower [string trim [lindex $fields $idx_vio]]]
            if {$cur_vio ne $val} {
                if {$row_errs < 3} {
                    puts "ERROR: Round $r row $rows vio_out mismatch: exp=$val got=$cur_vio"
                }
                incr row_errs
            }
        }
    }
    close $fh
    incr total_samples $rows
    if {$rows < 1024 || $row_errs > 0} {
        puts "ERROR: Round $r FAILED (rows=$rows row_errs=$row_errs)"
        incr err_rounds
        break
    }
    if {(($r + 1) % 10 == 0) || ($r == 0) || ($r + 1 == $rounds)} {
        puts "  Round [expr {$r + 1}]/${rounds}: OK (rows=$rows, vio=0x$val, csv=${fsize}B)"
    }
}

set dt_ms [expr {[clock milliseconds] - $t_start}]
close_hw_target
disconnect_hw_server
close_hw_manager

if {$err_rounds > 0} {
    puts "=== VIVADO ILA STRESS FAILED: err_rounds=$err_rounds ==="
    exit 1
}
set avg_ms [format "%.1f" [expr {double($dt_ms) / $rounds}]]
puts "=== VIVADO ILA STRESS PASSED: ${rounds}/${rounds} rounds, ${total_samples} samples, 0 bit errors, total=${dt_ms} ms (${avg_ms} ms/capture) ==="
exit 0

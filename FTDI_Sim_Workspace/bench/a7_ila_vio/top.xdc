set_property SEVERITY {Warning} [get_drc_checks NSTD-1]
set_property SEVERITY {Warning} [get_drc_checks UCIO-1]
create_clock -period 15.000 -name cfgmclk [get_pins u_startupe2/CFGMCLK]
set_property BITSTREAM.GENERAL.COMPRESS TRUE [current_design]

# cs2mmt-linux-switch: the Linux side of the multi-boot PC (plain C, libc only).
# `make` builds bin/cs2mmt-linux-switch as a static x86-64 binary (committed, so the PC needs no
# C compiler); it reuses the agent's TOML reader and the sentinel's JSON and string helpers.
CC ?= cc
WARN = -std=c11 -Wall -Wextra -Wformat=2 -Wshadow -Wno-unused-parameter
INC = -I../winagent/launcher/src -I../sentinel/src
SRC = src/linux_switch.c ../winagent/launcher/src/toml.c ../winagent/launcher/src/sbuf.c ../winagent/launcher/src/plat_posix.c ../sentinel/src/json.c
HDR = ../winagent/launcher/src/plat.h ../winagent/launcher/src/toml.h ../sentinel/src/json.h ../sentinel/src/util.h

all: bin/cs2mmt-linux-switch

bin/cs2mmt-linux-switch: $(SRC) $(HDR)
	mkdir -p bin
	$(CC) -O2 $(WARN) -D_DEFAULT_SOURCE -D_POSIX_C_SOURCE=200809L $(INC) -static -s -o $@ $(SRC)

clean:
	rm -f bin/cs2mmt-linux-switch

.PHONY: all clean

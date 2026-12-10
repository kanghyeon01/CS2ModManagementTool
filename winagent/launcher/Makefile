# cs2mmt-agent: the resident part of the Windows agent (plain C). The Windows build is a GUI
# program (-mwindows): it never opens a console window. `make win` cross-compiles it with
# MinGW-w64 into ../bin/cs2mmt-agent.exe (committed, so the PC needs no C compiler);
# `make` builds the POSIX variant used by the tests.
CC ?= cc
WINCC ?= x86_64-w64-mingw32-gcc
WARN = -std=c11 -Wall -Wextra -Wformat=2 -Wshadow -Wno-unused-parameter
INC = -Isrc -I../../sentinel/src
SRC = src/agent.c src/toml.c src/sbuf.c ../../sentinel/src/json.c
HDR = src/plat.h src/toml.h ../../sentinel/src/json.h ../../sentinel/src/util.h

all: cs2mmt-agent

cs2mmt-agent: $(SRC) src/plat_posix.c $(HDR)
	$(CC) -O2 $(WARN) -D_DEFAULT_SOURCE $(INC) -o $@ $(SRC) src/plat_posix.c

win: ../bin/cs2mmt-agent.exe

../bin/cs2mmt-agent.exe: $(SRC) src/plat_win.c $(HDR)
	mkdir -p ../bin
	$(WINCC) -O2 $(WARN) -mwindows -static -s $(INC) -o $@ $(SRC) src/plat_win.c -lshell32

clean:
	rm -f cs2mmt-agent

.PHONY: all win clean

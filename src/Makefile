CC      = arm-mingw32ce-gcc
STRIP   = arm-mingw32ce-strip
CFLAGS  = -O2 -Wall -finput-charset=UTF-8
LDFLAGS =

all: probe.exe

probe.exe: probe.c
	$(CC) $(CFLAGS) -o $@ $< $(LDFLAGS)
	$(STRIP) $@
	file $@

clean:
	rm -f *.exe *.o

.PHONY: all clean

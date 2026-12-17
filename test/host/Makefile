# Host build of the protocol core + test. Needs any C compiler (gcc/clang).
#   make run
CC ?= cc
CORE := ../../components/joycon
CFLAGS ?= -std=gnu11 -O1 -g -Wall -Wextra -Werror -Wno-unused-function
CPPFLAGS += -I$(CORE)/include -I$(CORE) -DJC_HOST_LOG_LEVEL=1
SRCS := test_joycon.c $(CORE)/joycon.c $(CORE)/jc_imu.c $(CORE)/jc_nfc.c $(CORE)/jc_data.c

test_joycon: $(SRCS) $(CORE)/include/joycon.h $(CORE)/jc_internal.h
	$(CC) $(CPPFLAGS) $(CFLAGS) -o $@ $(SRCS) -lm

run: test_joycon
	./test_joycon

clean:
	rm -f test_joycon test_joycon.exe

.PHONY: run clean

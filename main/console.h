/* console.h - Line based serial console for testing without wiring buttons. */
#pragma once

void console_start(void);

/* Runs one console command (thread safe; output goes to the serial port).
 * Used by the web page for actions such as "pair" or "amiibo tap". */
void console_execute(const char *line);

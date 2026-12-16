// host_job.h's checks, on the PC: cc -std=gnu11 -Wall -Wextra -o /tmp/host_job_check host_job_check.c && /tmp/host_job_check
#include <stdlib.h>
#include "host_job.h"

static int failed;

static void check(const char *name, int passed)
{
	printf("%s %s\n", passed ? "PASS" : "FAIL", name);
	failed += !passed;
}

static FILE *file_of(const char *text)
{
	FILE *file = tmpfile();
	fputs(text, file);
	rewind(file);
	return file;
}

static int read_text(struct host_job *job, const char *text)
{
	FILE *file = file_of(text);
	const int read = host_read_job(job, file);
	fclose(file);
	return read;
}

static int whole(const char *text)
{
	FILE *file = file_of(text);
	const int read = host_whole_assembly(file);
	fclose(file);
	return read;
}

static const char *reason(const char *tail, int status, int signal)
{
	static char text[60];
	host_exit_reason(tail, status, signal, text, sizeof text);
	return text;
}

int main(void)
{
	struct host_job job, rest;
	char text[2048];
	check("a job of several", read_text(&job, "--aot=static,asmonly,hybrid\r\nOne\r\nTwo.Plugin\nThree\nmessage:Compiling three\nenv:A=1\nenv:B=2\n") &&
		job.assembly_count == 3 && !strcmp(job.assemblies[1], "Two.Plugin") && job.kept_count == 3 &&
		!strcmp(job.message, "Compiling three") && !job.continued);
	FILE *file = tmpfile();
	host_write_rest(&job, 1, file);
	rewind(file);
	check("the rest of it", host_read_job(&rest, file) && rest.assembly_count == 2 && !strcmp(rest.assemblies[0], "Two.Plugin") &&
		!strcmp(rest.options, job.options) && rest.kept_count == 3 && !strcmp(rest.kept[1], "env:A=1") &&
		!strcmp(rest.message, "Compiling three") && rest.continued);
	fclose(file);
	check("a job with its own outfile", !read_text(&job, "--aot=static,outfile=/game:/aot/X.s\nX\n") && !strcmp(job.message, HOST_DEFAULT_MESSAGE));
	check("no job", !read_text(&job, "") && !read_text(&job, "--aot=static\n") && !read_text(&job, "Hello\nX\n"));
	check("a message outside ASCII", read_text(&job, "--aot=a\nX\nmessage:K\xc3\xa4\xc3\xa4nnet\xc3\xa4\xc3\xa4n\n") && !strcmp(job.message, HOST_DEFAULT_MESSAGE));
	check("an empty message", read_text(&job, "--aot=a\nX\nmessage:\n") && !strcmp(job.message, HOST_DEFAULT_MESSAGE));
	read_text(&job, "--aot=a\nX\nmessage:0123456789012345678901234567890123456789012345678901234567\n");
	check("a message as long as fits", strlen(job.message) == HOST_MESSAGE_MAX && job.message[57] == '7');
	read_text(&job, "--aot=a\nX\nmessage:01234567890123456789012345678901234567890123456789012345678\n");
	check("a longer one is cut", strlen(job.message) == HOST_MESSAGE_MAX && !strcmp(job.message + 54, "4..."));
	strcpy(text, "--aot=a\n");
	for (int i = 0; i < 100; i++)
		sprintf(text + strlen(text), "A%d\n", i);
	check("more than fit", read_text(&job, text) && job.assembly_count == HOST_JOB_ASSEMBLIES);

	check("whole output", whole(".text\nxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\n\t.balign 8\nmem_end:\n") && whole("mem_end:"));
	check("cut output", !whole("") && !whole("mem_e") && !whole(".text 1\n\t.balign 8\nmem_end") && !whole(".text 1\n\t.balign 8\n"));

	int left, top;
	host_place(400, 60, 1280, 720, 560, &left, &top);
	check("a small picture", left == 440 && top == 530);
	host_place(1280, 720, 1280, 720, 560, &left, &top);
	check("a full one", left == 0 && top == 0);
	host_place(600, 400, 1280, 720, 560, &left, &top);
	check("a tall one", left == 340 && top == 320);

	check("an exception", !strcmp(reason("x\n[ERROR] FATAL UNHANDLED EXCEPTION: System.Exception: no\n  at A\n", 1, 0), "unhandled exception: System.Exception: no"));
	check("the last of two", !strcmp(reason("XboxApp: unhandled: first\n* Assertion at a.c:1, condition `x' not met\n", 134, 6), "runtime assertion at a.c:1, condition `x' not met"));
	check("a signal", !strcmp(reason("nothing", 134, 6), "ended by signal 6 (abort)"));
	check("a status", !strcmp(reason("", 7, 0), "ended with status 7"));
	// 21 + 37 bytes, then a two-byte character whose second half doesn't fit in 59.
	check("cut inside a character", !strcmp(reason("XboxApp: unhandled: 0123456789012345678901234567890123456\xc3\xa4\xc3\xa4\n", 1, 0),
		"unhandled exception: 0123456789012345678901234567890123456"));
	printf("%d failed\n", failed);
	return failed != 0;
}

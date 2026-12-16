// host.c's parts that touch no console: a compile job's file (game:\aot\job.txt), where the app's picture goes on the
// compile screen, and the one-line reason in game:\last-exit.txt. Static functions over plain C, so that
// host_job_check.c tests them on the PC. CONSOLE.md, "Images in .ni.dll files", has the files' formats.
#ifndef HOST_JOB_H
#define HOST_JOB_H

#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

// A job: the compiler's options, the assemblies it compiles, one after another, and what the screen says meanwhile.
// The message is one line of the host's font at twice its size, 20 pixels a character, with room for its three dots.
enum { HOST_JOB_ASSEMBLIES = 64, HOST_JOB_LINES = 32, HOST_JOB_TEXT = 512, HOST_MESSAGE_MAX = 58 };
#define HOST_DEFAULT_MESSAGE "Compiling, please wait"

struct host_job {
	// "--aot=...", as Mono's driver takes it.
	char options[HOST_JOB_TEXT];
	// Every other line the runs after this one need too: "env:" and "message:".
	char *kept[HOST_JOB_LINES];
	int kept_count;
	char *assemblies[HOST_JOB_ASSEMBLIES];
	int assembly_count;
	char message[HOST_MESSAGE_MAX + 1];
	// The job is the rest of one whose compiler ended the title: its output goes after that one's.
	int continued;
};

// The text for the compile screen. One the font can't show (it has printable ASCII alone) is left out, and one too long
// for the screen is cut.
static void host_set_message(char message[HOST_MESSAGE_MAX + 1], const char *text)
{
	for (const char *c = text; *c; c++)
		if ((unsigned char)*c < 0x20 || (unsigned char)*c > 0x7E)
			return;
	if (!*text)
		return;
	const size_t length = strlen(text);
	if (length <= HOST_MESSAGE_MAX)
		memcpy(message, text, length + 1);
	else
		snprintf(message, HOST_MESSAGE_MAX + 1, "%.*s...", HOST_MESSAGE_MAX - 3, text);
}

static char *host_copy(const char *text)
{
	const size_t bytes = strlen(text) + 1;
	char *copy = malloc(bytes);
	if (copy)
		memcpy(copy, text, bytes);
	return copy;
}

// Reads a job. Returns 1 for one of several assemblies that the host compiles one after another, writing aot\<name>.s;
// 0 for anything else, such as a job that names its own outfile=, which Mono's driver runs as it is. The message is read
// either way.
static int host_read_job(struct host_job *job, FILE *file)
{
	char line[HOST_JOB_TEXT];
	memset(job, 0, sizeof *job);
	strcpy(job->message, HOST_DEFAULT_MESSAGE);
	if (!fgets(line, sizeof line, file))
		return 0;
	line[strcspn(line, "\r\n")] = '\0';
	strcpy(job->options, line);
	while (fgets(line, sizeof line, file)) {
		line[strcspn(line, "\r\n")] = '\0';
		if (strncmp(line, "message:", 8) == 0)
			host_set_message(job->message, line + 8);
		if (strcmp(line, "continued") == 0)
			job->continued = 1;
		else if (strncmp(line, "message:", 8) == 0 || strncmp(line, "env:", 4) == 0) {
			if (job->kept_count < HOST_JOB_LINES && (job->kept[job->kept_count] = host_copy(line)) != NULL)
				job->kept_count++;
		} else if (line[0] && strncmp(line, "--", 2) != 0) {
			if (job->assembly_count < HOST_JOB_ASSEMBLIES && (job->assemblies[job->assembly_count] = host_copy(line)) != NULL)
				job->assembly_count++;
		}
	}
	return strncmp(job->options, "--aot=", 6) == 0 && !strstr(job->options, "outfile=") && job->assembly_count > 0;
}

// Writes the job again with the assemblies from first on, for the next start of the title.
static int host_write_rest(const struct host_job *job, int first, FILE *file)
{
	fprintf(file, "%s\ncontinued\n", job->options);
	for (int i = first; i < job->assembly_count; i++)
		fprintf(file, "%s\n", job->assemblies[i]);
	for (int i = 0; i < job->kept_count; i++)
		fprintf(file, "%s\n", job->kept[i]);
	return ferror(file) ? -1 : 0;
}

// Whether a file is the compiler's whole output: "mem_end:" is the last line it writes, so a file without it was cut
// off, by a full drive for one (the compiler doesn't check its writes).
static int host_whole_assembly(FILE *file)
{
	char end[32];
	if (fseek(file, 0, SEEK_END) != 0)
		return 0;
	const long size = ftell(file), wanted = size < (long)sizeof end - 1 ? size : (long)sizeof end - 1;
	if (size <= 0 || fseek(file, size - wanted, SEEK_SET) != 0 || fread(end, 1, (size_t)wanted, file) != (size_t)wanted)
		return 0;
	end[wanted] = '\0';
	char *last = end + strlen(end);
	while (last > end && (last[-1] == '\n' || last[-1] == '\r'))
		*--last = '\0';
	return last - end >= 8 && strcmp(last - 8, "mem_end:") == 0;
}

// Where a picture as wide as width and as high as height goes: centred across the screen and, down it, on middle, moved
// as far as keeps it on the screen; so a picture of the screen's size fills it.
static void host_place(int width, int height, int screen_width, int screen_height, int middle, int *left, int *top)
{
	*left = (screen_width - width) / 2;
	*top = middle - height / 2;
	if (*top + height > screen_height)
		*top = screen_height - height;
	if (*top < 0)
		*top = 0;
}

// What ended the app, from the end of its log: the last line that says so, without what stands before it, or a plain
// sentence with the signal or the status. One line, at most reason_bytes.
static void host_exit_reason(const char *tail, int status, int signal, char *reason, size_t reason_bytes)
{
	static const struct {
		const char *text;
		const char *says;
	} signs[] = {
		{"FATAL UNHANDLED EXCEPTION: ", "unhandled exception: "},
		{"XboxApp: unhandled: ", "unhandled exception: "},
		{"* Assertion", "runtime assertion"},
	};
	const char *found = NULL;
	const char *says = "";
	for (size_t i = 0; i < sizeof signs / sizeof signs[0]; i++)
		for (const char *at = tail; (at = strstr(at, signs[i].text)) != NULL; at += strlen(signs[i].text))
			if (!found || at + strlen(signs[i].text) > found) {
				found = at + strlen(signs[i].text);
				says = signs[i].says;
			}
	if (found) {
		size_t length = strcspn(found, "\r\n");
		snprintf(reason, reason_bytes, "%s%.*s", says, (int)length, found);
		// A cut in the middle of a UTF-8 character leaves the start of one, which is taken off.
		size_t end = strlen(reason);
		if (end == reason_bytes - 1 && end > 0 && ((unsigned char)reason[end - 1] & 0x80)) {
			while (end > 0 && ((unsigned char)reason[end - 1] & 0xC0) == 0x80)
				end--;
			reason[end > 0 ? end - 1 : 0] = '\0';
		}
	} else if (signal) {
		snprintf(reason, reason_bytes, "ended by signal %d%s", signal, signal == 6 ? " (abort)" : "");
	} else {
		snprintf(reason, reason_bytes, "ended with status %d", status);
	}
}

#endif

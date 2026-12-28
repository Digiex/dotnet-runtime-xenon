/* xsdk.ld for tests/stub.c, a title with no C runtime: its entry is stub_start and xsdk_start is not pulled in. Link
   with -Wl,--defsym=stub_base=0x82000000 (link_stub.sh). */
OUTPUT_FORMAT("elf32-powerpc")
OUTPUT_ARCH(powerpc:common)
ENTRY(stub_start)

SECTIONS
{
	/* Titles load at 0x82000000; elf2xex puts the PE headers in the first 4 KB. */
	. = stub_base + 0x1000;
	.rdata : {
		*(.rodata .rodata.* .gnu.linkonce.r.*)
		*(.sdata2 .sdata2.* .sbss2 .sbss2.*)
		*(.gcc_except_table .gcc_except_table.*)
	}
	/* start.c registers this with libgcc's unwinder; the zero word ends the list, as crtend.o would. */
	.eh_frame : {
		__eh_frame_start = .;
		KEEP(*(.eh_frame))
		LONG(0)
	}

	. = ALIGN(0x10000);
	.text : {
		/* Imports first: Xenia runs a tail call's target as the caller (xenia:src/xenia/cpu/ppc/ppc_scanner.cc:204). */
		*(.text.xsdk_thunk_*)
		*(.text .text.*)
	}

	/* The constructor and destructor lists are writable sections, so they go with the data. */
	. = ALIGN(0x10000);
	.preinit_array : {
		__preinit_array_start = .;
		KEEP(*(.preinit_array))
		__preinit_array_end = .;
	}
	.init_array : {
		__init_array_start = .;
		KEEP(*(SORT_BY_INIT_PRIORITY(.init_array.*)))
		KEEP(*(.init_array))
		__init_array_end = .;
	}
	.fini_array : {
		__fini_array_start = .;
		KEEP(*(SORT_BY_INIT_PRIORITY(.fini_array.*)))
		KEEP(*(.fini_array))
		__fini_array_end = .;
	}
	.data : {
		*(.data .data.* .gnu.linkonce.d.*)
		*(.sdata .sdata.*)
	}
	.bss : {
		*(.sbss .sbss.* .bss .bss.* COMMON)
	}

	/* Executable memory for a recompiler: its own 64 KB-aligned pages, which elf2xex marks Code (milestone 55,
	   docs/scope/55-windows-threads-and-memory.md). A title defines a .jit input section of the size it wants; without
	   one this is empty and costs nothing. */
	. = ALIGN(0x10000);
	.jit : {
		xsdk_jit_start = .;
		KEEP(*(.jit .jit.*))
		xsdk_jit_end = .;
	}

	.xsdk.imports 0 : {
		KEEP(*(.xsdk.imports))
	}

	/DISCARD/ : {
		*(.comment .note.* .gnu.attributes)
	}
}

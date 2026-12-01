// Headless: decompile the named functions of the current program into a C file.
// Args: <output file> <function name>...
import ghidra.app.script.GhidraScript;
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.program.model.listing.Function;
import java.io.FileWriter;
import java.io.PrintWriter;

public class DecompileFns extends GhidraScript {
    @Override
    public void run() throws Exception {
        String[] args = getScriptArgs();
        DecompInterface decomp = new DecompInterface();
        decomp.openProgram(currentProgram);
        try (PrintWriter w = new PrintWriter(new FileWriter(args[0]))) {
            for (int i = 1; i < args.length; i++) {
                boolean found = false;
                for (Function f : currentProgram.getFunctionManager().getFunctions(true)) {
                    if (!f.getName().equals(args[i])) continue;
                    found = true;
                    DecompileResults r = decomp.decompileFunction(f, 600, monitor);
                    w.println("// ==== " + f.getName() + " @ " + f.getEntryPoint() + " (" + f.getBody().getNumAddresses() + " bytes)");
                    w.println(r.decompileCompleted() ? r.getDecompiledFunction().getC() : "// FAILED: " + r.getErrorMessage());
                }
                if (!found) w.println("// ==== " + args[i] + ": not found");
            }
        }
        decomp.dispose();
    }
}

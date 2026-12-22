using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SkaldPatcher
{
    internal static class Program
    {
        private const ulong ReinforcementPackGogId = 1214557486UL;

        static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.Error.WriteLine("Usage: SkaldPatcher <path-to-SKALDAssembly.dll> [output-path]");
                return 2;
            }

            string inputPath = Path.GetFullPath(args[0]);
            string outputPath = args.Length >= 2 ? Path.GetFullPath(args[1]) : inputPath;
            string oskDllPath = args.Length >= 3 ? Path.GetFullPath(args[2]) : null;
            string managedDir = Path.GetDirectoryName(inputPath) ?? ".";

            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(managedDir);
            if (!string.IsNullOrEmpty(oskDllPath))
                resolver.AddSearchDirectory(Path.GetDirectoryName(oskDllPath));

            var readerParams = new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadWrite = false,
                InMemory = true,
            };

            using var asm = AssemblyDefinition.ReadAssembly(inputPath, readerParams);
            var module = asm.MainModule;

            PatchGogManager(module, oskDllPath, resolver);
            PatchControllerInput(module);
            if (!string.IsNullOrEmpty(oskDllPath))
                PatchTextPopupsForOsk(module, oskDllPath, resolver);

            // Safety check: ensure we never accidentally introduced a .NET 8 System.Private.CoreLib reference
            if (module.AssemblyReferences.Any(r => r.Name == "System.Private.CoreLib"))
                throw new InvalidOperationException("Patched assembly unexpectedly references System.Private.CoreLib!");

            string tmpOut = outputPath + ".tmp";
            asm.Write(tmpOut);
            if (File.Exists(outputPath))
                File.Delete(outputPath);
            File.Move(tmpOut, outputPath);

            Console.WriteLine($"[SkaldPatcher] Patched successfully: {outputPath}");
            return 0;
        }

        private static void PatchGogManager(ModuleDefinition module, string oskDllPath, IAssemblyResolver resolver)
        {
            var gogType = module.GetTypes().FirstOrDefault(t => t.Name == "GogManager");
            if (gogType == null)
                throw new InvalidOperationException("GogManager type not found in SKALDAssembly.dll");

            var initField = gogType.Fields.FirstOrDefault(f => f.Name == "galaxyFullyInitialized")
                ?? throw new InvalidOperationException("GogManager.galaxyFullyInitialized field not found");

            // Init(): this.galaxyFullyInitialized = true; return;
            var initMethod = gogType.Methods.First(m => m.Name == "Init");
            ReplaceBody(initMethod, il =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stfld, initField);
                il.Emit(OpCodes.Ret);
            });

            // OnEnable(): this.Init(); return;
            var onEnable = gogType.Methods.First(m => m.Name == "OnEnable");
            ReplaceBody(onEnable, il =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, initMethod);
                il.Emit(OpCodes.Ret);
            });

            // Void no-ops (avoid any GalaxyCSharpGlue P/Invoke)
            string[] voidNoOps =
            {
                "Update", "OnDisable", "OnApplicationQuit",
                "ListenersInit", "ListenersDispose",
                "StartStatsAndAchievements", "ShutdownStatsAndAchievements", "ShutdownAllFeatureClasses",
                "SignInGalaxy", "SignInCredentials", "SignOut", "ShowOverlayWithWebPage"
            };
            foreach (var name in voidNoOps)
            {
                foreach (var m in gogType.Methods.Where(x => x.Name == name))
                {
                    ReplaceBody(m, il => il.Emit(OpCodes.Ret));
                }
            }

            // IsSignedIn / IsLoggedOn -> false
            foreach (var name in new[] { "IsSignedIn", "IsLoggedOn" })
            {
                foreach (var m in gogType.Methods.Where(x => x.Name == name))
                {
                    ReplaceBody(m, il =>
                    {
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ret);
                    });
                }
            }

            // GetCurrentGameLanguage() -> "english"
            var getLang = gogType.Methods.FirstOrDefault(m => m.Name == "GetCurrentGameLanguage");
            if (getLang != null)
            {
                ReplaceBody(getLang, il =>
                {
                    il.Emit(OpCodes.Ldstr, "english");
                    il.Emit(OpCodes.Ret);
                });
            }

            // IsDlcInstalled(ulong productID) -> SkaldPortOsk.IsDlcInstalled(productID) (netstandard2.0 clean!)
            var isDlc = gogType.Methods.First(m => m.Name == "IsDlcInstalled");
            if (!string.IsNullOrEmpty(oskDllPath))
            {
                using var oskAsm = AssemblyDefinition.ReadAssembly(oskDllPath, new ReaderParameters { AssemblyResolver = resolver });
                var helperDlc = oskAsm.MainModule.GetType("SkaldPort.SkaldPortOsk")?.Methods.FirstOrDefault(m => m.Name == "IsDlcInstalled")
                    ?? throw new InvalidOperationException("SkaldPortOsk.IsDlcInstalled not found");
                var helperDlcRef = module.ImportReference(helperDlc);
                ReplaceBody(isDlc, il =>
                {
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Call, helperDlcRef);
                    il.Emit(OpCodes.Ret);
                });
            }
            else
            {
                ReplaceBody(isDlc, il =>
                {
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I8, unchecked((long)ReinforcementPackGogId));
                    il.Emit(OpCodes.Ceq);
                    il.Emit(OpCodes.Ret);
                });
            }

            Console.WriteLine("[SkaldPatcher] Patched GogManager (offline init + Reinforcement Pack DLC check)");
        }

        private static void PatchControllerInput(ModuleDefinition module)
        {
            var cic = module.GetTypes().FirstOrDefault(t => t.Name == "ControllerInputControl");
            if (cic == null)
                throw new InvalidOperationException("ControllerInputControl type not found");

            // 1. Remap buttonBack (336 -> 341 = JoystickButton11 = Android SELECT)
            //    and buttonMenu (337 -> 340 = JoystickButton10 = Android START)
            var cctor = cic.Methods.First(m => m.Name == ".cctor");
            var instrs = cctor.Body.Instructions;
            int remappedButtons = 0;
            for (int i = 0; i + 2 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldc_I4 &&
                    instrs[i + 2].OpCode == OpCodes.Stsfld &&
                    instrs[i + 2].Operand is FieldReference fr)
                {
                    int val = (int)instrs[i].Operand;
                    if (fr.Name == "buttonBack" && val == 336)
                    {
                        instrs[i].Operand = 341; // KeyCode.JoystickButton11 (Android BUTTON_SELECT)
                        remappedButtons++;
                    }
                    else if (fr.Name == "buttonMenu" && val == 337)
                    {
                        instrs[i].Operand = 340; // KeyCode.JoystickButton10 (Android BUTTON_START)
                        remappedButtons++;
                    }
                }
            }
            if (remappedButtons != 2)
                throw new InvalidOperationException($"Expected 2 button remaps in ControllerInputControl..cctor, got {remappedButtons}");

            // 2. In ControllerInputControl.update(), OR TriggerLeft/TriggerRight axis check with
            //    Input.GetKey(JoystickButton6=336 / JoystickButton7=337) so Android L2/R2 keys work reliably
            var update = cic.Methods.First(m => m.Name == "update");
            MethodReference inputGetKey = null;
            foreach (var t in module.GetTypes())
            {
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "UnityEngine.Input" &&
                            mr.Name == "GetKey" &&
                            mr.Parameters.Count == 1 &&
                            mr.Parameters[0].ParameterType.FullName == "UnityEngine.KeyCode")
                        {
                            inputGetKey = mr;
                            break;
                        }
                    }
                    if (inputGetKey != null) break;
                }
                if (inputGetKey != null) break;
            }
            if (inputGetKey == null)
                throw new InvalidOperationException("UnityEngine.Input.GetKey(KeyCode) reference not found");

            var il = update.Body.GetILProcessor();
            int patchedTriggers = 0;
            for (int i = 0; i < update.Body.Instructions.Count; i++)
            {
                var ins = update.Body.Instructions[i];
                if (ins.OpCode == OpCodes.Ldstr && ins.Operand is string s &&
                    (s == "TriggerLeft" || s == "TriggerRight"))
                {
                    // Pattern: ldstr "TriggerLeft", call GetAxis, ldc.r4 0, cgt, callvirt InputValue::update(bool)
                    if (i + 4 < update.Body.Instructions.Count &&
                        update.Body.Instructions[i + 3].OpCode == OpCodes.Cgt &&
                        update.Body.Instructions[i + 4].OpCode == OpCodes.Callvirt)
                    {
                        int keyCode = (s == "TriggerLeft") ? 336 : 337; // JoystickButton6 (L2), JoystickButton7 (R2)
                        var callUpdate = update.Body.Instructions[i + 4];
                        il.InsertBefore(callUpdate, il.Create(OpCodes.Ldc_I4, keyCode));
                        il.InsertBefore(callUpdate, il.Create(OpCodes.Call, inputGetKey));
                        il.InsertBefore(callUpdate, il.Create(OpCodes.Or));
                        patchedTriggers++;
                        i += 3;
                    }
                }
            }
            if (patchedTriggers != 2)
                throw new InvalidOperationException($"Expected 2 trigger patches in ControllerInputControl.update, got {patchedTriggers}");

            Console.WriteLine("[SkaldPatcher] Patched ControllerInputControl (Select=Joy11, Start=Joy10, L2/R2=axis|Joy6/7)");
        }

        private static void PatchTextPopupsForOsk(ModuleDefinition module, string oskDllPath, IAssemblyResolver resolver)
        {
            using var oskAsm = AssemblyDefinition.ReadAssembly(oskDllPath, new ReaderParameters { AssemblyResolver = resolver });
            var syncDef = oskAsm.MainModule.GetType("SkaldPort.SkaldPortOsk")?.Methods.FirstOrDefault(m => m.Name == "Sync")
                ?? throw new InvalidOperationException("SkaldPort.SkaldPortOsk.Sync not found in " + oskDllPath);
            var syncRef = module.ImportReference(syncDef);

            int patched = 0;
            foreach (var popupName in new[] { "PopUpName", "PopUpSaveRename", "PopUpCreateSave" })
            {
                var t = module.GetTypes().FirstOrDefault(x => x.Name == popupName);
                if (t == null)
                    throw new InvalidOperationException($"Popup type {popupName} not found");
                var handle = t.Methods.First(m => m.Name == "handle" && m.Parameters.Count == 0);
                var consoleInputField = t.Fields.First(f => f.Name == "consoleInput");
                var maxLengthField = t.Fields.First(f => f.Name == "maxLength");

                // Insert right before the call to PopUpBase::handle() (which follows the isHandled() early return)
                var instrs = handle.Body.Instructions;
                Instruction target = null;
                for (int i = 1; i < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Call &&
                        instrs[i].Operand is MethodReference mr &&
                        mr.DeclaringType.Name == "PopUpBase" &&
                        mr.Name == "handle")
                    {
                        target = instrs[i - 1]; // ldarg.0 before PopUpBase::handle()
                        break;
                    }
                }
                if (target == null)
                    throw new InvalidOperationException($"PopUpBase::handle() call not found in {popupName}.handle()");

                // Redirect ONLY pre-existing branches jumping to `target` (e.g. `brfalse.s` after `isHandled()`)
                // BEFORE inserting our own `brfalse.s target` so we never redirect our own branch!
                var il = handle.Body.GetILProcessor();
                var firstNew = il.Create(OpCodes.Ldarg_0);
                foreach (var ins in handle.Body.Instructions)
                {
                    if (ReferenceEquals(ins.Operand, target))
                        ins.Operand = firstNew;
                }

                il.InsertBefore(target, firstNew);
                il.InsertBefore(target, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(target, il.Create(OpCodes.Ldflda, consoleInputField));
                il.InsertBefore(target, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(target, il.Create(OpCodes.Ldfld, maxLengthField));
                il.InsertBefore(target, il.Create(OpCodes.Call, syncRef));
                il.InsertBefore(target, il.Create(OpCodes.Brfalse_S, target));
                il.InsertBefore(target, il.Create(OpCodes.Ret));
                patched++;
            }

            Console.WriteLine($"[SkaldPatcher] Wired TouchScreenKeyboard OSK into {patched} text popups");
        }

        private static void ReplaceBody(MethodDefinition m, Action<ILProcessor> emit)
        {
            m.Body.Instructions.Clear();
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            m.Body.InitLocals = false;
            var il = m.Body.GetILProcessor();
            emit(il);
        }
    }
}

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
            {
                PatchTextPopupsForOsk(module, oskDllPath, resolver);
                PatchPerformance(module, oskDllPath, resolver);
            }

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

        private static void PatchPerformance(ModuleDefinition module, string oskDllPath, IAssemblyResolver resolver)
        {
            using var oskAsm = AssemblyDefinition.ReadAssembly(oskDllPath, new ReaderParameters { AssemblyResolver = resolver });
            var fastType = oskAsm.MainModule.GetType("SkaldPort.SkaldFast")
                ?? throw new InvalidOperationException("SkaldPort.SkaldFast not found in " + oskDllPath);

            MethodReference Fast(string name) =>
                module.ImportReference(fastType.Methods.First(m => m.Name == name));

            // 1. DarknessControl.colorInTile(TextureData target, int x, int y, float level)
            var texDataType = module.GetTypes().First(t => t.FullName == "TextureTools/TextureData");
            var fColors = texDataType.Fields.First(f => f.Name == "colors");
            var fWidth = texDataType.Fields.First(f => f.Name == "width");
            var fHeight = texDataType.Fields.First(f => f.Name == "height");
            var fComp = texDataType.Fields.First(f => f.Name == "compressionOffsetArray");
            var fOverlayColor = texDataType.Fields.First(f => f.Name == "overlayColor");
            var mClearComp = texDataType.Methods.First(m => m.Name == "clearCompression");
            var mEnsureSize = texDataType.Methods.First(m => m.Name == "ensureSize" && m.Parameters.Count == 2);
            var mIsEmpty = texDataType.Methods.First(m => m.Name == "isEmpty" && m.Parameters.Count == 0);

            var darknessType = module.GetTypes().First(t => t.FullName == "MapIllustrator/DarknessControl");
            var mColorInTile = darknessType.Methods.First(m => m.Name == "colorInTile" && m.Parameters.Count == 4);
            var fastColorInTile = Fast("ColorInTile");
            ReplaceBody(mColorInTile, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Call, fastColorInTile);
                il.Append(ret);
            });

            // 2. TextureData.applyOverlay(TextureData target)
            var mOverlay1 = texDataType.Methods.First(m => m.Name == "applyOverlay" && m.Parameters.Count == 1);
            var fastOverlayFull = Fast("ApplyOverlayFull");
            ReplaceBody(mOverlay1, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastOverlayFull);
                il.Append(ret);
            });

            // 3. TextureData.applyOverlay(int x, int y, TextureData target)
            var mOverlay3 = texDataType.Methods.First(m => m.Name == "applyOverlay" && m.Parameters.Count == 3);
            var fastOverlayXY = Fast("ApplyOverlayXY");
            ReplaceBody(mOverlay3, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fOverlayColor);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Call, fastOverlayXY);
                il.Append(ret);
            });

            // 4. TextureData.applyUnderlay(TextureData target)
            var mUnderlay1 = texDataType.Methods.First(m => m.Name == "applyUnderlay" && m.Parameters.Count == 1);
            var fastUnderlayFull = Fast("ApplyUnderlayFull");
            ReplaceBody(mUnderlay1, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastUnderlayFull);
                il.Append(ret);
            });

            // 5. TextureData.applyUnderlay(int x, int y, TextureData target)
            var mUnderlay3 = texDataType.Methods.First(m => m.Name == "applyUnderlay" && m.Parameters.Count == 3);
            var fastUnderlayXY = Fast("ApplyUnderlayXY");
            ReplaceBody(mUnderlay3, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fOverlayColor);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Call, fastUnderlayXY);
                il.Append(ret);
            });

            // 6. TextureData.applyNightOverlay(TextureData target)
            var mNight = texDataType.Methods.First(m => m.Name == "applyNightOverlay" && m.Parameters.Count == 1);
            var fastNight = Fast("ApplyNightOverlay");
            ReplaceBody(mNight, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastNight);
                il.Append(ret);
            });

            // 7. TextureData.applyOverlayAddative(int x, int y, TextureData target)
            var mAdd = texDataType.Methods.First(m => m.Name == "applyOverlayAddative" && m.Parameters.Count == 3);
            var fastAdd = Fast("ApplyOverlayAdditiveXY");
            ReplaceBody(mAdd, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Callvirt, mClearComp);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Call, fastAdd);
                il.Append(ret);
            });

            // 8. TextureData.copyToTarget(TextureData target)
            var mCopy = texDataType.Methods.First(m => m.Name == "copyToTarget" && m.Parameters.Count == 1);
            var fastCopy = Fast("CopyOpaque");
            ReplaceBody(mCopy, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Brfalse_S, ret);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Callvirt, mEnsureSize);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastCopy);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fComp);
                il.Emit(OpCodes.Stfld, fComp);
                il.Append(ret);
            });

            // 9. TextureData.compress()
            var mCompress = texDataType.Methods.First(m => m.Name == "compress" && m.Parameters.Count == 0);
            var fastCompress = Fast("Compress");
            ReplaceBody(mCompress, il =>
            {
                var ret = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mIsEmpty);
                il.Emit(OpCodes.Brtrue_S, ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastCompress);
                il.Emit(OpCodes.Stfld, fComp);
                il.Append(ret);
            });

            // 10. TextureData.bakeTexture2D(Texture2D target) -> SetPixels32 + Apply(false, false)
            var mBake = texDataType.Methods.First(m => m.Name == "bakeTexture2D" && m.Parameters.Count == 1);
            var fastBake = Fast("BakeTexture2D");
            ReplaceBody(mBake, il =>
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastBake);
                il.Emit(OpCodes.Ret);
            });

            // 11. ImageOutlineDrawer.getOutline(int x, int y, Color32 color, TextureData input)
            var outlineType = module.GetTypes().First(t => t.FullName == "ImageOutlineDrawer");
            var fResult = outlineType.Fields.First(f => f.Name == "result");
            var fSprite = outlineType.Fields.First(f => f.Name == "sprite");
            var texDataCtor = texDataType.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 2 &&
                m.Parameters[0].ParameterType.FullName == "System.Int32" &&
                m.Parameters[1].ParameterType.FullName == "System.Int32");
            var spriteType = module.GetTypes().First(t => t.FullName == "TextureTools/Sprite");
            var spriteCtor = spriteType.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 3);
            var fSpriteX = spriteType.Fields.First(f => f.Name == "x");
            var fSpriteY = spriteType.Fields.First(f => f.Name == "y");
            var mGetOutline = outlineType.Methods.First(m => m.Name == "getOutline" && m.Parameters.Count == 4);
            var fastOutline = Fast("MakeOutline");
            ReplaceBody(mGetOutline, il =>
            {
                mGetOutline.Body.InitLocals = true;
                var vW = new VariableDefinition(module.TypeSystem.Int32);
                var vH = new VariableDefinition(module.TypeSystem.Int32);
                mGetOutline.Body.Variables.Add(vW);
                mGetOutline.Body.Variables.Add(vH);

                var haveResult = il.Create(OpCodes.Ldarg_0);
                var afterResult = il.Create(OpCodes.Ldarg_0);
                var haveSprite = il.Create(OpCodes.Ldarg_0);
                var afterSprite = il.Create(OpCodes.Ldarg_S, mGetOutline.Parameters[3]);

                // w = input.width + 2; h = input.height + 2;
                il.Emit(OpCodes.Ldarg_S, mGetOutline.Parameters[3]);
                il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vW);

                il.Emit(OpCodes.Ldarg_S, mGetOutline.Parameters[3]);
                il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vH);

                // if (this.result == null) this.result = new TextureData(w, h); else this.result.ensureSize(w, h);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fResult);
                il.Emit(OpCodes.Brtrue_S, haveResult);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vW);
                il.Emit(OpCodes.Ldloc, vH);
                il.Emit(OpCodes.Newobj, texDataCtor);
                il.Emit(OpCodes.Stfld, fResult);
                il.Emit(OpCodes.Br_S, afterResult);

                il.Append(haveResult);
                il.Emit(OpCodes.Ldfld, fResult);
                il.Emit(OpCodes.Ldloc, vW);
                il.Emit(OpCodes.Ldloc, vH);
                il.Emit(OpCodes.Callvirt, mEnsureSize);

                // this.result.clearCompression();
                il.Append(afterResult);
                il.Emit(OpCodes.Ldfld, fResult);
                il.Emit(OpCodes.Callvirt, mClearComp);

                // if (this.sprite == null) this.sprite = new Sprite(x, y, this.result); else { sprite.x = x; sprite.y = y; }
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSprite);
                il.Emit(OpCodes.Brtrue_S, haveSprite);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fResult);
                il.Emit(OpCodes.Newobj, spriteCtor);
                il.Emit(OpCodes.Stfld, fSprite);
                il.Emit(OpCodes.Br_S, afterSprite);

                il.Append(haveSprite);
                il.Emit(OpCodes.Ldfld, fSprite);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, fSpriteX);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSprite);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Stfld, fSpriteY);

                // SkaldFast.MakeOutline(input.colors, input.width, input.height, color, this.result.colors);
                il.Append(afterSprite);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Ldarg_S, mGetOutline.Parameters[3]);
                il.Emit(OpCodes.Ldfld, fWidth);
                il.Emit(OpCodes.Ldarg_S, mGetOutline.Parameters[3]);
                il.Emit(OpCodes.Ldfld, fHeight);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fResult);
                il.Emit(OpCodes.Ldfld, fColors);
                il.Emit(OpCodes.Call, fastOutline);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSprite);
                il.Emit(OpCodes.Ret);
            });

            // 12. GUIControl.getOutputTexture2D() -> create without mipmaps (mipChain = false)
            var guiType = module.GetTypes().First(t => t.FullName == "GUIControl");
            var fOutTex = guiType.Fields.First(f => f.Name == "outputTexture2D");
            var mGetOutTex = guiType.Methods.First(m => m.Name == "getOutputTexture2D" && m.Parameters.Count == 0);
            var objEq = mGetOutTex.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .First(mr => mr != null && mr.DeclaringType.FullName == "UnityEngine.Object" && mr.Name == "op_Equality");
            var fastCreateOutTex = Fast("CreateOutputTexture2D");
            ReplaceBody(mGetOutTex, il =>
            {
                var done = il.Create(OpCodes.Ldsfld, fOutTex);
                il.Emit(OpCodes.Ldsfld, fOutTex);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, objEq);
                il.Emit(OpCodes.Brfalse_S, done);
                il.Emit(OpCodes.Call, fastCreateOutTex);
                il.Emit(OpCodes.Stsfld, fOutTex);
                il.Append(done);
                il.Emit(OpCodes.Ret);
            });

            // 13. GUIControl.setSprite() -> reuse Sprite when texture unchanged
            var fSpriteRenderer = guiType.Fields.First(f => f.Name == "spriteRenderer");
            var mSetSprite = guiType.Methods.First(m => m.Name == "setSprite" && m.Parameters.Count == 0);
            var fastEnsureSprite = Fast("EnsureSprite");
            ReplaceBody(mSetSprite, il =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fSpriteRenderer);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, mGetOutTex);
                il.Emit(OpCodes.Call, fastEnsureSprite);
                il.Emit(OpCodes.Ret);
            });

            // 14. Map.calculateNeighbourLightValue(int x, int y) -> allocation-free 4-neighbor check
            var mapType = module.GetTypes().First(t => t.FullName == "Map");
            var fTileGrid = mapType.Fields.First(f => f.Name == "tileGrid");
            var gridType = module.GetTypes().First(t => t.FullName == "MapTileGrid");
            var mGridValid = gridType.Methods.First(m => m.Name == "isTileValid" && m.Parameters.Count == 2);
            var mGridGet = gridType.Methods.First(m => m.Name == "getTile" && m.Parameters.Count == 2);
            var tileType = module.GetTypes().First(t => t.FullName == "MapTile");
            var mGetTargetLight = tileType.Methods.First(m => m.Name == "getTargetLightLevel" && m.Parameters.Count == 0);
            var mCalcLight = mapType.Methods.First(m => m.Name == "calculateNeighbourLightValue" && m.Parameters.Count == 2);
            ReplaceBody(mCalcLight, il =>
            {
                mCalcLight.Body.InitLocals = true;
                var vGrid = new VariableDefinition(gridType);
                var vSelf = new VariableDefinition(module.TypeSystem.Single);
                var vMax = new VariableDefinition(module.TypeSystem.Single);
                var vN = new VariableDefinition(module.TypeSystem.Single);
                mCalcLight.Body.Variables.Add(vGrid);
                mCalcLight.Body.Variables.Add(vSelf);
                mCalcLight.Body.Variables.Add(vMax);
                mCalcLight.Body.Variables.Add(vN);

                var validCenter = il.Create(OpCodes.Ldloc, vGrid);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fTileGrid);
                il.Emit(OpCodes.Stloc, vGrid);

                il.Emit(OpCodes.Ldloc, vGrid);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, mGridValid);
                il.Emit(OpCodes.Brtrue_S, validCenter);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Ret);

                il.Append(validCenter);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, mGridGet);
                il.Emit(OpCodes.Callvirt, mGetTargetLight);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, vSelf);
                il.Emit(OpCodes.Stloc, vMax);

                void EmitNeighbor(int dx, int dy)
                {
                    var next = il.Create(OpCodes.Nop);
                    il.Emit(OpCodes.Ldloc, vGrid);
                    il.Emit(OpCodes.Ldarg_1);
                    if (dx != 0) { il.Emit(OpCodes.Ldc_I4, dx); il.Emit(OpCodes.Add); }
                    il.Emit(OpCodes.Ldarg_2);
                    if (dy != 0) { il.Emit(OpCodes.Ldc_I4, dy); il.Emit(OpCodes.Add); }
                    il.Emit(OpCodes.Callvirt, mGridValid);
                    il.Emit(OpCodes.Brfalse_S, next);

                    il.Emit(OpCodes.Ldloc, vGrid);
                    il.Emit(OpCodes.Ldarg_1);
                    if (dx != 0) { il.Emit(OpCodes.Ldc_I4, dx); il.Emit(OpCodes.Add); }
                    il.Emit(OpCodes.Ldarg_2);
                    if (dy != 0) { il.Emit(OpCodes.Ldc_I4, dy); il.Emit(OpCodes.Add); }
                    il.Emit(OpCodes.Callvirt, mGridGet);
                    il.Emit(OpCodes.Callvirt, mGetTargetLight);
                    il.Emit(OpCodes.Stloc, vN);

                    il.Emit(OpCodes.Ldloc, vN);
                    il.Emit(OpCodes.Ldloc, vMax);
                    il.Emit(OpCodes.Ble_Un_S, next);
                    il.Emit(OpCodes.Ldloc, vN);
                    il.Emit(OpCodes.Stloc, vMax);

                    il.Append(next);
                }

                EmitNeighbor(0, 1);
                EmitNeighbor(0, -1);
                EmitNeighbor(1, 0);
                EmitNeighbor(-1, 0);

                il.Emit(OpCodes.Ldloc, vSelf);
                il.Emit(OpCodes.Ldloc, vMax);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldc_R4, 0.5f);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Ret);
            });

            Console.WriteLine("[SkaldPatcher] Applied native NEON blitter, mipmap-less Texture2D, Sprite reuse, and allocation-free lightmap patches");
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

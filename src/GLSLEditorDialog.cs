using System;
using System.Linq;
using Eto.Forms;
using System.ComponentModel;
using ghgl.CodeEditor;

namespace ghgl
{
    class GLSLEditorDialog : Form
    {
        static int _dlgOpenCount;
        public static bool EditorsOpen { get { return _dlgOpenCount > 0; } }

        class SimpleCommand : Eto.Forms.Command
        {
            public SimpleCommand(string text, Action action)
            {
                MenuText = text;
                Executed += (s, e) => action();
            }
        }

        class EditorPage : INotifyPropertyChanged
        {
            readonly TabControl _tabControl;
            public EditorPage(TabControl tab)
            {
                _tabControl = tab;
            }
            bool _visible;
            public bool Visible
            {
                get { return _visible; }
                set
                {
                    if(_visible!=value)
                    {
                        _visible = value;
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Visible"));
                    }
                }
            }
            public ShaderEditorControl Control { get; set; }
            public CheckCommand CheckCommand { get; set; }

            public event PropertyChangedEventHandler PropertyChanged;
        }

        EditorPage[] _shaderControls;
        TabControl _tabarea;
        ListBox _errorList;

        void ShowTab(ShaderType type)
        {
            var sc = _shaderControls[(int)type];
            if (sc.Control == null)
            {
                var model = DataContext as GLSLViewModel;
                var editor = new ShaderEditorControl(type, model);
                if (type == ShaderType.Slang)
                    editor.RegisterCompletionsLegacyProviderAsync(GhglCompletionProvider.GetSlangCompletion, GhglCompletionProvider.SlangTriggers);
                else
                    editor.RegisterCompletionsLegacyProviderAsync(GhglCompletionProvider.GetCompletion, GhglCompletionProvider.Triggers);
                sc.Control = editor;
                sc.Control.ShaderCompiled += OnShadersCompiled;
            }

            int index = -1;
            for (int i=0; i<_tabarea.Pages.Count; i++)
            {
                var ctrl = _tabarea.Pages[i].Content as ShaderEditorControl;
                if (ctrl.ShaderType == type)
                    return;
                if((int)ctrl.ShaderType > (int)type)
                {
                    _tabarea.Pages.Insert(i, new TabPage() { Text=sc.Control.Title, Content=sc.Control});
                    index = i;
                    break;
                }
            }
            if (-1 == index)
            {
                _tabarea.Pages.Add(new TabPage() { Text = sc.Control.Title, Content = sc.Control });
                index = _tabarea.Pages.Count - 1;
            }
            _tabarea.SelectedIndex = index;
            sc.Visible = true;
        }

        void HideTab(ShaderType type)
        {
            var sc = _shaderControls[(int)type];
            if (sc.Control == null)
            {
                sc.Visible = false;
                return;
            }

            for (int i = 0; i < _tabarea.Pages.Count; i++)
            {
                var ctrl = _tabarea.Pages[i].Content as ShaderEditorControl;
                if (ctrl.ShaderType == type)
                {
                    _tabarea.Pages.Remove(_tabarea.Pages[i]);
                    sc.Control = null;
                    sc.Visible = false;
                }
            }
        }

        public bool Canceled { get; set; }

        public GLSLEditorDialog(GLSLViewModel model, bool includeTessellationShaders, string componentName)
        {
            _dlgOpenCount++;
            _tabarea = new TabControl();
            bool isSlang = model.Language == ShaderLanguage.Slang;
            _shaderControls = new EditorPage[(int)ShaderType.Slang + 1];
            var checkCommand = new CheckCommand[_shaderControls.Length];
            for (int i = 0; i < _shaderControls.Length; i++)
            {
                ShaderType st = (ShaderType)i;
                _shaderControls[i] = new EditorPage(_tabarea);
                checkCommand[i] = new CheckCommand();
                checkCommand[i].DataContext = _shaderControls[i];
                checkCommand[i].MenuText = st.ToString()+" Shader";
                checkCommand[i].BindDataContext<bool>("Checked", "Visible");
                int current = i;
                checkCommand[i].CheckedChanged += (s, e) => {
                    if (checkCommand[current].Checked)
                        ShowTab(st);
                    else
                        HideTab(st);
                };
            }


            DataContext = model;
            bool isCompute = isSlang && model.Slang.IsCompute;
            bool isWrangle = isCompute && model.Slang.IsWrangle;
            Title = isWrangle ? $"Slang Wrangle - {componentName}" : isCompute ? $"Slang Compute Shader - {componentName}" : isSlang ? $"Slang Shader - {componentName}" : $"GLSL Shader - {componentName}";

            var uniformBuiltinMenu = new ButtonMenuItem { Text = "Insert Built-In Uniform" };
            if (isWrangle) // these are parameters of the function
                AddSlangBuiltIns(uniformBuiltinMenu, SlangBuiltIn.WrangleParameters, bi => bi.Declaration);
            else if (isCompute)
                AddSlangBuiltIns(uniformBuiltinMenu, SlangBuiltIn.ComputeUniforms, bi => $"{bi.UniformDeclaration};");
            if (isWrangle)
                uniformBuiltinMenu.Text = "Insert Built-In Parameter";
            else if (isSlang)
                AddSlangBuiltIns(uniformBuiltinMenu, SlangBuiltIn.Uniforms, bi => $"{bi.UniformDeclaration};");
            else foreach(var bi in BuiltIn.GetUniformBuiltIns())
            {
                var menuitem = uniformBuiltinMenu.Items.Add(new SimpleCommand(bi.Name, ()=>InsertBuiltIn(bi, true)));
                menuitem.ToolTip = $"({bi.DataType}) {bi.Description}";
            }

            var attributeBuiltinMenu = new ButtonMenuItem { Text = "Insert Built-In Attribute" };
            if (isSlang) // these are parameters of the vertex function
                AddSlangBuiltIns(attributeBuiltinMenu, SlangBuiltIn.VertexInputs, bi => bi.Declaration);
            else foreach(var bi in BuiltIn.GetAttributeBuiltIns())
            {
                var menuitem = attributeBuiltinMenu.Items.Add(new SimpleCommand(bi.Name, () => InsertBuiltIn(bi, false)));
                menuitem.ToolTip = $"({bi.DataType}) {bi.Description}";
            }

            var functionBuiltinMenu = new ButtonMenuItem { Text = "Insert Function (glslify)" };
            var glslBuiltinMenu = new ButtonMenuItem { Text = "StackGL Items" };
            foreach (var package in GlslifyPackage.AvailablePackages)
            {
                MenuItem menuitem = null;
                bool isStackGl = package.Name.Equals("matcap", StringComparison.OrdinalIgnoreCase) ||
                    package.Name.StartsWith("glsl-", StringComparison.OrdinalIgnoreCase);
                if (isStackGl)
                    menuitem = glslBuiltinMenu.Items.Add(new SimpleCommand(package.Name, () => InsertGlslifyFunction(package)));
                else
                    menuitem = functionBuiltinMenu.Items.Add(new SimpleCommand(package.Name, () => InsertGlslifyFunction(package)));

                menuitem.ToolTip = $"{package.Description}\n{package.HomePage}";
            }
            functionBuiltinMenu.Items.Add(glslBuiltinMenu);

            Menu = new MenuBar
            {
                Items = {
                    new ButtonMenuItem
                    {
                        Text = "&File",
                        Items = {new SimpleCommand("&Save", SaveGLSL) }
                    },
                    new ButtonMenuItem
                    {
                        Text = "&Edit",
                        Items = {
                            uniformBuiltinMenu,
                            attributeBuiltinMenu,
                            functionBuiltinMenu,
                            new SeparatorMenuItem(),
                            new SimpleCommand("glslify code", GlslifyCode)
                        }
                    },
                    new ButtonMenuItem
                    {
                        Text = "&View",
                        Items =
                        {
                            checkCommand[(int)ShaderType.Vertex],
                            checkCommand[(int)ShaderType.Geometry],
                            checkCommand[(int)ShaderType.Fragment],
                        }
                    }
                }
            };
            if (isSlang)
            {
                // glslify is only for GLSL, and there is only one tab
                var edit = (ButtonMenuItem)Menu.Items[1];
                edit.Items.Clear();
                edit.Items.Add(uniformBuiltinMenu);
                if (!isCompute)
                    edit.Items.Add(attributeBuiltinMenu);
                edit.Items.Add(CreateImportMenu());
                if (isCompute && !isWrangle)
                {
                    var insertFunction = new SimpleCommand("Insert Compute Function", () => ActiveEditorControl()?.InsertText(NewComputeFunction));
                    insertFunction.ToolTip = $"The functions run in the order that they are in the code. Add an input named {ComputeIteration.RepeatPrefix} followed by the name of a function " +
                        $"to run it more than once in every step, and {ComputeIteration.CountPrefix} followed by the name to use another number than {ComputeIteration.CountName}";
                    edit.Items.Add(insertFunction);
                }
                Menu.Items.RemoveAt(2);
            }
            Resizable = true;
            Size = new Eto.Drawing.Size(600, 600);

            var DefaultButton = new Button() { Text = "OK", Command = new SimpleCommand("OK", () => Close()) };
            var AbortButton = new Button() { Text = "Cancel", Command = new SimpleCommand("Cancel", () =>
            {
                Canceled = true;
                Close();
            }) };
            var button_stack = new StackLayout
            {
                Padding = 5,
                Orientation = Orientation.Horizontal,
                Items = { null, DefaultButton, AbortButton }
            };

            // Just show the common shaders by default
            if (isSlang)
                ShowTab(ShaderType.Slang);
            else
            {
                ShowTab(ShaderType.Vertex);
                if (includeTessellationShaders)
                {
                    ShowTab(ShaderType.TessellationControl);
                    ShowTab(ShaderType.TessellationEval);
                }
                ShowTab(ShaderType.Geometry);
                ShowTab(ShaderType.Fragment);
            }
            //ShowTab(ShaderType.TransformFeedbackVertex);
            _tabarea.SelectedIndex = 0;

            _errorList = new ListBox();
            _errorList.Height = 40;

            Content = new StackLayout
            {
                Padding = new Eto.Drawing.Padding(5),
                Orientation = Orientation.Vertical,
                Spacing = 5,
                Items = {
                    new StackLayoutItem(_tabarea, HorizontalAlignment.Stretch, true),
                    new StackLayoutItem(_errorList, HorizontalAlignment.Stretch),
                    new StackLayoutItem(button_stack, HorizontalAlignment.Stretch)
                },
            };
            GLShaderComponentBase.AnimationTimerEnabled = true;
            OnShadersCompiled(null, EventArgs.Empty);
        }

        protected override void OnClosed(EventArgs e)
        {
            _dlgOpenCount--;
            base.OnClosed(e);
        }
        private void OnShadersCompiled(object sender, EventArgs e)
        {
            GLSLViewModel model = DataContext as GLSLViewModel;
            if (model != null)
            {
                var errors = model.AllCompileErrors();
                _errorList.Items.Clear();
                if(errors.Length==0)
                {
                    _errorList.Items.Add("Compile output (no errors)");
                    _errorList.TextColor = Eto.Drawing.Colors.Gray;
                }
                else
                {
                    _errorList.TextColor = Eto.Drawing.Colors.Red;
                    foreach(var err in errors)
                        _errorList.Items.Add(err.ToString());
                }
            }
        }

        void SaveGLSL()
        {
            var model = DataContext as GLSLViewModel;
            var saveDlg = new SaveFileDialog();
            if (model.Language == ShaderLanguage.Slang)
                saveDlg.Filters.Add(new FileFilter("Slang file", new string[] { "slang" }));
            else
                saveDlg.Filters.Add(new FileFilter("Text file", new string[] { "txt" }));
            if( saveDlg.ShowDialog(this) == DialogResult.Ok )
            {
                model.SaveAs(saveDlg.FileName);
            }
        }

        void GlslifyCode()
        {
            var model = DataContext as GLSLViewModel;
            var shaderCtrl = ActiveEditorControl();
            if (shaderCtrl == null || model == null)
                return;

            string code = model.GetCode(shaderCtrl.ShaderType);
            if (code.Contains("#pragma glslify:"))
            {
                string processedCode = GlslifyPackage.GlslifyCode(code);
                shaderCtrl.SetTextAsync(processedCode);
            }

        }

        ShaderEditorControl ActiveEditorControl()
        {
            return _tabarea.SelectedPage.Content as ShaderEditorControl;
        }

        ButtonMenuItem CreateImportMenu()
        {
            var rc = new ButtonMenuItem { Text = "Import Rhino Module" };
            foreach (string name in Rhino.Display.ShaderLibrary.GetRhinoModuleNames())
            {
                var menuitem = rc.Items.Add(new SimpleCommand(name, () => ActiveEditorControl()?.InsertText($"import {name};\n")));
                menuitem.ToolTip = DescribeModule(name);
            }
            return rc;
        }

        // The first comment in the source, without its title and the notes for developers of Rhino
        static string DescribeModule(string name)
        {
            var lines = (Rhino.Display.ShaderLibrary.GetRhinoModuleSource(name) ?? "").Split('\n').Select(l => l.Trim());
            return string.Join("\n", lines.Skip(1).TakeWhile(l => l.StartsWith("// ")).Select(l => l.Substring(3)));
        }

        const string NewComputeFunction = @"[shader(""compute"")]
[numthreads(64, 1, 1)]
void NewFunction(uint3 id : SV_DispatchThreadID)
{
}
";

        void AddSlangBuiltIns(ButtonMenuItem menu, System.Collections.Generic.IEnumerable<SlangBuiltIn> builtIns, Func<SlangBuiltIn, string> getText)
        {
            foreach (var builtIn in builtIns)
            {
                string text = getText(builtIn);
                var menuitem = menu.Items.Add(new SimpleCommand(builtIn.Name, () => ActiveEditorControl()?.InsertText(text)));
                menuitem.ToolTip = $"({builtIn.Declaration}) {builtIn.Description}";
            }
        }

        async void InsertBuiltIn(BuiltIn b, bool asUniform)
        {
            var shaderCtrl = ActiveEditorControl();
            if (shaderCtrl == null)
                return;
            if (asUniform)
            {
                string text = $"uniform {b.DataType} {b.Name};";
                await shaderCtrl.InsertText(text);
            }
            else
            {
                //layout(location = 1) in vec4 vcolor;
                string code = await shaderCtrl.GetTextAsync();
                code = code.Replace(" ", "");
                int count = 0;
                int index = code.IndexOf("(location=", 0);
                while(index >=0)
                {
                    count++;
                    index = code.IndexOf("(location=", index+10);
                }
                string text = $"layout(location = {count}) in {b.DataType} {b.Name};";
                await shaderCtrl.InsertText(text);
            }
        }

        void InsertGlslifyFunction(GlslifyPackage package)
        {
            var shaderCtrl = ActiveEditorControl();
            if (shaderCtrl != null)
            {

                string text = package.PragmaLine(null);
                shaderCtrl.InsertText(text);
            }
        }
    }

}

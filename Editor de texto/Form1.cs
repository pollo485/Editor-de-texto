using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Diagnostics;

namespace Editor_de_texto
{
    public partial class Form1 : Form
    {
        public Form1()
        {
            InitializeComponent();
        }

        private void nuevaVentanaToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Form1 nueva = new Form1();
            nueva.Show();
        }

        private void abrirToolStripMenuItem_Click(object sender, EventArgs e)
        {
            OpenFileDialog ofd = new OpenFileDialog();
            if (ofd.ShowDialog() == DialogResult.OK)
                richTextBox1.Text = File.ReadAllText(ofd.FileName);
        }

        private void guardaeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            SaveFileDialog sfd = new SaveFileDialog();
            if (sfd.ShowDialog() == DialogResult.OK)
                File.WriteAllText(sfd.FileName, richTextBox1.Text);
        }

        private void salirToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Application.Exit();
        }

        private void CerrarVentanaToolStripMenuItem_Click(object sender, EventArgs e)
        {
            this.Close();
        }

        private void cortarToolStripMenuItem_Click(object sender, EventArgs e)
        {
            richTextBox1.Cut();
        }

        private void copiarToolStripMenuItem_Click(object sender, EventArgs e)
        {
            richTextBox1.Copy();
        }

        private void pegarToolStripMenuItem_Click(object sender, EventArgs e)
        {
            richTextBox1.Paste();
        }

        private void deshacerToolStripMenuItem_Click(object sender, EventArgs e)
        {
            richTextBox1.Undo();
        }

        private void repetirToolStripMenuItem_Click(object sender, EventArgs e)
        {
            richTextBox1.Redo();
        }

        private void fuenteToolStripMenuItem_Click(object sender, EventArgs e)
        {
            fontDialog1.Font = richTextBox1.Font;

            if (fontDialog1.ShowDialog() == DialogResult.OK)
            {
                richTextBox1.Font = fontDialog1.Font;
            }
        }

        private void colorDeFuenteToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (colorDialog1.ShowDialog() == DialogResult.OK)
            {
                richTextBox1.ForeColor = colorDialog1.Color;
            }

        }

        private void acercaDeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            MessageBox.Show("Version beta" + "\n" + "Hecho por: Jesus Alonso");
        }

        private void lexicoToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ClsLexico objLexico = new ClsLexico();
            objLexico.RecorrerCodigo(richTextBox1.Text);
            TablaLexico forma = new TablaLexico(richTextBox1.Text);
            forma.ShowDialog();
        }

        private void richTextBox1_TextChanged(object sender, EventArgs e)
        {
            ClsSintacitico objSintactico = new ClsSintacitico();

            var tablas = objSintactico.RecorrerCodigo(richTextBox1.Text);
            DataTable tablaTokens = tablas.Item1;
            DataTable tablaErrores = tablas.Item2;

            var tablasSint = objSintactico.RecorrerSintactico(tablaTokens, tablaErrores);
            DataTable tablaSintactica = tablasSint.Item1;
            tablaErrores = tablasSint.Item2;
            DataTable tablaVariables = tablasSint.Item3;

            tablaErrores = objSintactico.ErroresSemanticos(tablaSintactica, tablaVariables, tablaErrores);

            dgvPalabras.DataSource = tablaTokens;
            dgvErrores.DataSource = tablaErrores;
            dgvSintactico.DataSource = tablaSintactica;
            dgvVariables.DataSource = tablaVariables;
            listBLista.DataSource = objSintactico.GenerarListaPostFija(tablaSintactica);
        }

        private void depurarToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (dgvErrores.Rows.Count != 1)
            {
                richTEnsamblador.Text = "";
                MessageBox.Show("Hay errores en el codigo. Corrigelos antes de depurar.");
                return;
            }

            clsEnsamblador objEnsamblar = new clsEnsamblador();
            richTEnsamblador.Text = objEnsamblar.GenerarCodigo(
                (DataTable)dgvVariables.DataSource,
                (List<string>)listBLista.DataSource);

            try
            {
                string carpeta = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "ProgramasEmu8086");
                Directory.CreateDirectory(carpeta);

                string archivo = Path.Combine(carpeta, "programa.asm");
                File.WriteAllText(
                    archivo,
                    richTEnsamblador.Text.Replace("\r\n", "\n").Replace("\n", "\r\n"),
                    Encoding.ASCII);

                string exe = BuscarEmu8086();
                if (exe == null)
                {
                    MessageBox.Show("No se encontro emu8086. El archivo quedo guardado en:\n" + archivo);
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "\"" + archivo + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("No se pudo abrir emu8086:\n" + ex.Message);
            }
        }

        private string BuscarEmu8086()
        {
            string carpetaConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EditorDeTexto");
            string archivoConfig = Path.Combine(carpetaConfig, "emu8086.path");

            // 1) ruta guardada de una ejecucion anterior
            if (File.Exists(archivoConfig))
            {
                string guardada = File.ReadAllText(archivoConfig).Trim();
                if (File.Exists(guardada)) return guardada;
            }

            // 2) ubicaciones habituales
            string[] candidatos =
            {
                @"C:\emu8086\emu8086.exe",
                @"C:\Program Files (x86)\emu8086\emu8086.exe",
                @"C:\Program Files\emu8086\emu8086.exe"
            };
            foreach (string c in candidatos)
            {
                if (File.Exists(c))
                {
                    GuardarRutaEmu(carpetaConfig, archivoConfig, c);
                    return c;
                }
            }

            // 3) preguntar una sola vez
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Title = "Selecciona emu8086.exe";
                ofd.Filter = "emu8086|emu8086.exe|Ejecutables (*.exe)|*.exe";
                if (ofd.ShowDialog() == DialogResult.OK)
                {
                    GuardarRutaEmu(carpetaConfig, archivoConfig, ofd.FileName);
                    return ofd.FileName;
                }
            }
            return null;
        }

        private void GuardarRutaEmu(string carpeta, string archivo, string ruta)
        {
            Directory.CreateDirectory(carpeta);
            File.WriteAllText(archivo, ruta);
        }
    }
}

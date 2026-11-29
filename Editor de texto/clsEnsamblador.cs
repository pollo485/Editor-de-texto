using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Editor_de_texto
{
    internal class clsEnsamblador
    {
        Stack<(string tipo, int num)> pilaBloques = new Stack<(string, int)>();
        List<int> sinoImpreso = new List<int>();

        // Valor constante que se sabe que tiene cada variable en este punto del programa.
        // Si una variable no esta aqui, su valor es desconocido.
        Dictionary<string, double> valoresConocidos = new Dictionary<string, double>();

        static readonly Dictionary<string, string> saltoInverso = new Dictionary<string, string>
        {
            { "<",  "JGE" },
            { "<=", "JG"  },
            { ">",  "JLE" },
            { ">=", "JL"  },
            { "<>", "JE"  },
            { "==", "JNE" }
        };
        static readonly Dictionary<string, string> setSegunComparador = new Dictionary<string, string>
        {
            { "<",  "SETL"  },
            { "<=", "SETLE" },
            { ">",  "SETG"  },
            { ">=", "SETGE" },
            { "<>", "SETNE" },
            { "==", "SETE"  }
        };

        static bool EsLogico(string t)
        {
            return t == "y" || t == "o" || t == "&&" || t == "||";
        }

        static bool EsAritmetico(string t)
        {
            return t == "+" || t == "-" || t == "*" || t == "/";
        }

        static bool EsCondicionCompuesta(List<string> p, int desde)
        {
            for (int k = desde + 1; k < p.Count; k++)
            {
                if (p[k].StartsWith("inicioSi") || p[k].StartsWith("inicioMientras"))
                    return false;
                if (EsLogico(p[k]))
                    return true;
            }
            return false;
        }

        // ---------- Utilidades de folding ----------

        // true si el token es un numero literal (10, 3.5, -2)
        static bool TryNumero(string tok, out double valor)
        {
            valor = 0;
            if (string.IsNullOrEmpty(tok)) return false;
            char c = tok[0];
            bool pareceNumero = char.IsDigit(c) || ((c == '-' || c == '.') && tok.Length > 1);
            if (!pareceNumero) return false;
            return double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out valor);
        }

        static string FormatearNumero(double v)
        {
            return v.ToString("0.##########", CultureInfo.InvariantCulture);
        }

        static double Operar(string op, double a, double b, bool enteros)
        {
            switch (op)
            {
                case "+": return a + b;
                case "-": return a - b;
                case "*": return a * b;
                default: return enteros ? Math.Truncate(a / b) : a / b; // "/"
            }
        }

        static bool Comparar(string op, double a, double b)
        {
            switch (op)
            {
                case "<": return a < b;
                case "<=": return a <= b;
                case ">": return a > b;
                case ">=": return a >= b;
                case "<>": return a != b;
                default: return a == b; // "=="
            }
        }

        // Si el token es una variable con valor conocido, devuelve ese valor como texto.
        // Si no, devuelve el token tal cual.
        string Resolver(string tok)
        {
            if (valoresConocidos.TryGetValue(tok, out double v))
                return FormatearNumero(v);
            return tok;
        }

        static void MarcarEnUso(DataTable vars, string tok)
        {
            foreach (DataRow r in vars.Rows)
            {
                if (r["Variable"].ToString() == tok && r["Tipo"].ToString() != "Proc")
                {
                    r["En uso"] = "Si";
                    return;
                }
            }
        }

        // ---------- Uso de registros del CPU ----------
        // Registros que guardan resultados intermedios en lugar de memoria.
        // ax y dx se reservan para mul/div, y si como auxiliar para el divisor/factor.
        // OJO: no nombres variables de tu lenguaje bx, cx ni di.
        static readonly string[] poolRegistros = { "bx", "cx", "di" };
        List<string> regsLibres = new List<string>();
        HashSet<string> regsOcupados = new HashSet<string>();

        void ReiniciarRegistros()
        {
            regsLibres = poolRegistros.ToList();
            regsOcupados.Clear();
        }

        // true si el token es un registro que ahora mismo guarda un resultado intermedio
        bool EsRegistro(string tok)
        {
            return regsOcupados.Contains(tok);
        }

        // Devuelve un registro libre o null si ya no hay
        string TomarRegistro()
        {
            if (regsLibres.Count == 0) return null;
            string r = regsLibres[0];
            regsLibres.RemoveAt(0);
            regsOcupados.Add(r);
            return r;
        }

        void LiberarRegistro(string tok)
        {
            if (regsOcupados.Remove(tok))
                regsLibres.Insert(0, tok);
        }

        static bool EsInmediato(string tok)
        {
            return TryNumero(tok, out _) || tok.StartsWith("'") || tok.StartsWith("\"");
        }

        // Genera el codigo de  a (op) b  dejando el resultado en un registro.
        // Si ya no quedan registros libres, usa un temporal en memoria.
        string EmitirAritmetica(string op, string a, string b, ref int contTemp, out string resultado)
        {
            string cod = "";
            bool conmutativa = (op == "+" || op == "*");

            // Si solo b esta en un registro y la operacion es conmutativa, se invierte
            // para reutilizar ese registro como destino.
            if (conmutativa && !EsRegistro(a) && EsRegistro(b))
            {
                string t = a; a = b; b = t;
            }

            bool cargarA = !EsRegistro(a);
            string destino = a; // si a ya esta en un registro, el resultado se queda ahi
            if (cargarA)
            {
                destino = TomarRegistro();
                if (destino == null)
                {
                    contTemp++;
                    destino = $"temp{contTemp}"; // sin registros libres: memoria
                }
            }

            string w = EsRegistro(destino) ? destino : "ax"; // registro donde se calcula

            if (op == "+" || op == "-")
            {
                string instr = op == "+" ? "add" : "sub";
                if (cargarA) cod += $"mov {w}, {a} \n";
                cod += $"{instr} {w}, {b} \n";
                if (w != destino) cod += $"mov {destino}, {w} \n";
            }
            else
            {
                // mul y div trabajan sobre ax y necesitan el otro operando en registro o memoria
                cod += $"mov ax, {a} \n";
                string factor = b;
                if (!EsRegistro(b))
                {
                    cod += $"mov si, {b} \n";
                    factor = "si";
                }
                if (op == "*")
                    cod += $"mul {factor} \n";
                else
                    cod += $"xor dx, dx \ndiv {factor} \n";
                cod += $"mov {destino}, ax \n";
            }

            if (EsRegistro(b) && b != destino)
                LiberarRegistro(b);

            resultado = destino;
            return cod;
        }

        // Genera el cmp cuidando que sea valido: no admite un inmediato a la izquierda
        // ni memoria contra memoria, en esos casos carga el primer operando en ax.
        string EmitirCmp(string a, string b)
        {
            string cod = "";
            string izq = a;

            bool aMemoriaOInmediato = !EsRegistro(a);
            bool bMemoria = !EsInmediato(b) && !EsRegistro(b);

            if (aMemoriaOInmediato && (EsInmediato(a) || bMemoria))
            {
                cod += $"mov ax, {a} \n";
                izq = "ax";
            }

            cod += $"cmp {izq}, {b}\n";
            LiberarRegistro(a);
            LiberarRegistro(b);
            return cod;
        }

        public string GenerarCodigo(DataTable variables, List<string> postfijo)
        {
            postfijo = new List<string>(postfijo);
            string data = ".data \n";
            string codigo = "";
            int maxTemporales = 0;
            string renglonPost = "";
            int contadorTemporales = 0;
            int contadorSi = 0;
            int contadorMientras = 0;

            pilaBloques.Clear();
            sinoImpreso.Clear();
            valoresConocidos.Clear();
            ReiniciarRegistros();
            bool condicionCompuestaPendiente = false;

            // Se parte de que ninguna variable esta en uso; se van marcando al recorrer el codigo
            foreach (DataRow fila in variables.Rows)
                if (fila["Tipo"].ToString() != "Proc")
                    fila["En uso"] = "No";

            codigo += "\n.code \n";

            for (int i = 0; i < postfijo.Count; i++)
            {
                renglonPost = postfijo[i];
                if (postfijo[i] == "metodo")
                {
                    codigo += "PROC ";
                }
                else if (renglonPost.StartsWith("metodo_") && renglonPost != "metodo_iniM")
                {
                    if (renglonPost[7] == 'f')
                    {
                        codigo += "ENDP \n";
                    }
                    else
                    {
                        contadorTemporales = 0;
                        contadorSi = 0;
                        contadorMientras = 0;
                        valoresConocidos.Clear(); // un metodo puede llamarse desde cualquier lugar
                        codigo += postfijo[i].Replace("metodo_", "");
                        codigo += ": \n";
                    }
                }

                if (postfijo[i].StartsWith("sino"))
                {
                    contadorTemporales = 0;
                    valoresConocidos.Clear();
                    int num = pilaBloques.Peek().num;
                    sinoImpreso.Add(num);
                    codigo += "JMP FIN_ELSE" + num + " \n";
                    codigo += "ELSE" + num + ": \n";
                }
                else if (postfijo[i].StartsWith("si"))
                {
                    contadorTemporales = 0;
                    // No se limpia aqui: la condicion se evalua antes de ramificar, asi que
                    // todavia puede usar los valores conocidos. Se limpia en inicioSi.
                    contadorSi++;
                    pilaBloques.Push(("si", contadorSi));
                    codigo += "IF" + contadorSi + ": \n";
                }
                else if (postfijo[i].StartsWith("mientras"))
                {
                    contadorTemporales = 0;
                    valoresConocidos.Clear(); // el valor cambia en cada vuelta
                    contadorMientras++;
                    pilaBloques.Push(("mientras", contadorMientras));
                    codigo += "WHILE" + contadorMientras + ": \n";
                }
                else if (postfijo[i].StartsWith("finmientras"))
                {
                    valoresConocidos.Clear();
                    int num = pilaBloques.Pop().num;
                    codigo += "JMP WHILE" + num + " \n";
                    codigo += "FIN_WHILE" + num + ": \n";
                }

                if (postfijo[i] == "inicio")
                {
                    contadorTemporales = 0;
                    valoresConocidos.Clear();
                    codigo += "\nMAIN: \n";
                }
                else if (postfijo[i] == "fin")
                {
                    codigo += "END MAIN \n";
                }
                else if (postfijo[i].StartsWith("finsi"))
                {
                    valoresConocidos.Clear();
                    int num = pilaBloques.Pop().num;

                    if (!sinoImpreso.Contains(num))
                        codigo += "JMP FIN_ELSE" + num + "\nELSE" + num + ": \n";

                    codigo += "FIN_ELSE" + num + ": \n";
                }

                if (postfijo[i].StartsWith("inicioSi"))
                    valoresConocidos.Clear(); // dentro del bloque no se sabe por que rama se entra

                if (postfijo[i].StartsWith("inicioSi") || postfijo[i].StartsWith("inicioMientras"))
                    ReiniciarRegistros(); // la condicion ya termino, todos los registros quedan libres

                if (saltoInverso.ContainsKey(postfijo[i]) && EsCondicionCompuesta(postfijo, i))
                {
                    contadorTemporales++;
                    string temp = $"temp{contadorTemporales}";
                    MarcarEnUso(variables, postfijo[i - 2]);
                    MarcarEnUso(variables, postfijo[i - 1]);
                    codigo += EmitirCmp(Resolver(postfijo[i - 2]), Resolver(postfijo[i - 1]));
                    codigo += $"{setSegunComparador[postfijo[i]]} {temp} \n";

                    postfijo.RemoveRange(i - 2, 3);
                    postfijo.Insert(i - 2, temp);
                    i -= 2;
                    condicionCompuestaPendiente = true;
                }
                else if (EsLogico(postfijo[i]) && i >= 2)
                {
                    string op = (postfijo[i] == "y" || postfijo[i] == "&&") ? "AND" : "OR";

                    codigo += $"{op} {postfijo[i - 2]}, {postfijo[i - 1]} \n";

                    string resultado = postfijo[i - 2];
                    postfijo.RemoveRange(i - 2, 3);
                    postfijo.Insert(i - 2, resultado);
                    i -= 2;
                }
                else if ((postfijo[i].StartsWith("inicioSi") || postfijo[i].StartsWith("inicioMientras"))
                         && condicionCompuestaPendiente && pilaBloques.Count > 0)
                {
                    var bloque = pilaBloques.Peek();
                    string destino = bloque.tipo == "si" ? "ELSE" + bloque.num : "FIN_WHILE" + bloque.num;

                    codigo += $"cmp {postfijo[i - 1]}, 0\n";
                    codigo += $"JE {destino} \n";
                    condicionCompuestaPendiente = false;
                }
                else if (saltoInverso.ContainsKey(postfijo[i]) && pilaBloques.Count > 0)
                {
                    MarcarEnUso(variables, postfijo[i - 2]);
                    MarcarEnUso(variables, postfijo[i - 1]);

                    var bloque = pilaBloques.Peek();
                    string destino = bloque.tipo == "si" ? "ELSE" + bloque.num : "FIN_WHILE" + bloque.num;

                    string a = Resolver(postfijo[i - 2]);
                    string b = Resolver(postfijo[i - 1]);

                    if (TryNumero(a, out double ca) && TryNumero(b, out double cb))
                    {
                        // FOLDING relacional: ambos lados son constantes, el resultado se conoce ahora
                        if (Comparar(postfijo[i], ca, cb))
                        {
                            // Condicion siempre verdadera: no hace falta cmp ni salto
                            codigo += $"; {a} {postfijo[i]} {b} es verdadero \n";
                        }
                        else
                        {
                            // Condicion siempre falsa: salto incondicional, sin cmp
                            codigo += $"; {a} {postfijo[i]} {b} es falso \n";
                            codigo += $"JMP {destino} \n";
                        }
                    }
                    else
                    {
                        // Alguno es desconocido: se compara en tiempo de ejecucion
                        codigo += EmitirCmp(a, b);
                        codigo += $"{saltoInverso[postfijo[i]]} {destino} \n";
                    }
                }
                else if (postfijo[i] == "llamar")
                {
                    valoresConocidos.Clear(); // el metodo puede modificar cualquier variable
                    codigo += "CALL " + postfijo[i + 1] + " \n";
                }
                else if (postfijo[i] == "leer" || postfijo[i] == "imprimir")
                {
                    MarcarEnUso(variables, postfijo[i + 1]);
                    if (postfijo[i] == "leer")
                        valoresConocidos.Remove(postfijo[i + 1]); // ahora vale lo que escriba el usuario
                    codigo += postfijo[i] + ", " + postfijo[i + 1] + " \n";
                }
                else if (postfijo[i] == "inc" || postfijo[i] == "dec")
                {
                    MarcarEnUso(variables, postfijo[i + 1]);
                    valoresConocidos.Remove(postfijo[i + 1]);
                    codigo += $"{postfijo[i].ToUpper()} {postfijo[i + 1]}, {postfijo[i + 2]} \n";
                }

                // ---------- FOLDING de operaciones aritmeticas ----------
                if (EsAritmetico(postfijo[i]) && i >= 2)
                {
                    string operador = postfijo[i];

                    MarcarEnUso(variables, postfijo[i - 2]);
                    MarcarEnUso(variables, postfijo[i - 1]);

                    // Si un operando es una variable con valor conocido, se sustituye por su valor
                    string a = Resolver(postfijo[i - 2]);
                    string b = Resolver(postfijo[i - 1]);

                    if (TryNumero(a, out double va) && TryNumero(b, out double vb)
                        && !(operador == "/" && vb == 0))
                    {
                        // Los dos son constantes: se calcula ahora y NO se genera codigo
                        bool enteros = !a.Contains(".") && !b.Contains(".");
                        string resultado = FormatearNumero(Operar(operador, va, vb, enteros));

                        postfijo.RemoveRange(i - 2, 3);
                        postfijo.Insert(i - 2, resultado);
                        i -= 2;
                    }
                    else
                    {
                        // Alguno es desconocido: codigo real, con el resultado en un registro
                        codigo += EmitirAritmetica(operador, a, b, ref contadorTemporales, out string resultadoTok);

                        postfijo.RemoveRange(i - 2, 3);
                        postfijo.Insert(i - 2, resultadoTok);
                        i -= 2;
                    }
                }

                // ---------- Asignacion ----------
                if (postfijo[i] == "=" && i >= 2)
                {
                    string destino = postfijo[i - 2];
                    MarcarEnUso(variables, destino); // escribir en la variable tambien la usa
                    MarcarEnUso(variables, postfijo[i - 1]);
                    string origen = Resolver(postfijo[i - 1]);

                    if (TryNumero(origen, out double valor))
                    {
                        // Valor constante: se guarda directo y se recuerda para propagarlo
                        codigo += $"mov {destino}, {origen} \n";
                        valoresConocidos[destino] = valor;
                    }
                    else if (EsRegistro(origen))
                    {
                        // El resultado ya esta en un registro: se guarda directo en memoria
                        codigo += $"mov {destino}, {origen} \n";
                        valoresConocidos.Remove(destino);
                    }
                    else
                    {
                        // memoria a memoria no existe en ensamblador: se pasa por ax
                        codigo += $"mov ax, {origen} \nmov {destino}, ax \n";
                        valoresConocidos.Remove(destino);
                    }

                    ReiniciarRegistros(); // la sentencia termino, todos los registros quedan libres
                }

                if (contadorTemporales > maxTemporales)
                    maxTemporales = contadorTemporales;
            }

            // Solo se declaran las variables que el codigo generado realmente usa
            foreach (DataRow row in variables.Rows)
            {
                if (row["En uso"].ToString() != "Si") continue;

                switch (row["Tipo"].ToString())
                {
                    case "entero":
                        data += $"{row["Variable"]} db 0 \n";
                        break;
                    case "doble":
                        data += $"{row["Variable"]} dd 0.0 \n";
                        break;
                    case "cadena":
                        data += $"{row["Variable"]} db \"\" \n";
                        break;
                    case "caracter":
                        data += $"{row["Variable"]} db \"\" \n";
                        break;
                }
            }

            for (int t = 1; t <= maxTemporales; t++)
                data += $"temp{t} dw 0 \n";

            return data + codigo;
        }
    }
}
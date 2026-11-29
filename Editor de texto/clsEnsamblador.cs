using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Editor_de_texto
{
    internal class clsEnsamblador
    {
        static readonly string NL = Environment.NewLine;

        // ------------------------------------------------------------------
        //  Estado del generador
        // ------------------------------------------------------------------
        Stack<(string tipo, int num)> pilaBloques = new Stack<(string, int)>();
        HashSet<int> sinoImpreso = new HashSet<int>();

        // Valor constante que se sabe que tiene cada variable en este punto del programa
        Dictionary<string, double> valoresConocidos = new Dictionary<string, double>();
        // Tipo (entero, doble, cadena, caracter) de cada variable declarada
        Dictionary<string, string> tipos = new Dictionary<string, string>();
        // Cadenas literales que hay que declarar en .data
        List<string> literales = new List<string>();

        DataTable tablaVars;
        string metodoActual = "";
        int contBuffers, contTemp, maxTemp, contEtiq, contSi, contMientras;
        bool condicionPendiente;
        bool usaImprimirNum, usaLeerNum, usaNuevaLinea, usaImprimirDbl, usaLeerDbl;
        // Registros/temporales que ahora mismo guardan un resultado doble (punto fijo x100)
        HashSet<string> tokDoble = new HashSet<string>();

        // Salto cuando la comparacion es VERDADERA
        static readonly Dictionary<string, string> saltoVerdadero = new Dictionary<string, string>
        {
            { "<",  "JL"  },
            { "<=", "JLE" },
            { ">",  "JG"  },
            { ">=", "JGE" },
            { "<>", "JNE" },
            { "==", "JE"  }
        };

        // ------------------------------------------------------------------
        //  Utilidades de texto / clasificacion de tokens
        // ------------------------------------------------------------------
        static string I(string s) { return "    " + s + NL; }      // instruccion
        static string Et(string s) { return s + ":" + NL; }        // etiqueta

        static bool EsMarca(string t, string pref)
        {
            return t.Length > pref.Length
                && t.StartsWith(pref, StringComparison.Ordinal)
                && t.Skip(pref.Length).All(char.IsDigit);
        }

        static bool EsLogico(string t) { return t == "y" || t == "o" || t == "&&" || t == "||"; }
        static bool EsNegacion(string t) { return t == "!" || t == "no"; }
        static bool EsAritmetico(string t) { return t == "+" || t == "-" || t == "*" || t == "/" || t == "%" || t == "^"; }
        static bool EsComparador(string t) { return saltoVerdadero.ContainsKey(t); }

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

        // El 8086 no tiene punto flotante: los doble se guardan en punto fijo (valor x 100).
        // Un literal con punto (3.5) se emite como 350.
        static string Ent(string tok)
        {
            if (tok.Contains(".") && TryNumero(tok, out double v))
                return ((long)Math.Round(v * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
            return tok;
        }

        // true si el token es un valor doble: literal con punto, variable doble o resultado intermedio doble
        bool EsTokDoble(string tok)
        {
            if (tok.Contains(".") && TryNumero(tok, out _)) return true;
            return TipoDe(tok) == "doble" || tokDoble.Contains(tok);
        }

        static bool EsInmediato(string tok)
        {
            return TryNumero(tok, out _) || tok.StartsWith("'") || tok.StartsWith("\"");
        }

        static double Operar(string op, double a, double b, bool enteros)
        {
            switch (op)
            {
                case "+": return a + b;
                case "-": return a - b;
                case "*": return a * b;
                case "%": return a % b;
                case "^": return Math.Pow(a, b);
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
                default: return a == b;
            }
        }

        string Resolver(string tok)
        {
            if (valoresConocidos.TryGetValue(tok, out double v))
            {
                string s = FormatearNumero(v);
                if (TipoDe(tok) == "doble" && !s.Contains(".")) s += ".0";
                return s;
            }
            return tok;
        }

        void MarcarEnUso(string tok)
        {
            foreach (DataRow r in tablaVars.Rows)
            {
                if (r["Variable"].ToString() == tok && r["Tipo"].ToString() != "Proc")
                {
                    r["En uso"] = "Si";
                    return;
                }
            }
        }

        string TipoDe(string nombre)
        {
            return tipos.TryGetValue(nombre, out string t) ? t : "entero";
        }

        string NuevoTemp()
        {
            contTemp++;
            if (contTemp > maxTemp) maxTemp = contTemp;
            tokDoble.Remove("temp" + contTemp);
            return "temp" + contTemp;
        }

        string NuevaEtiqueta()
        {
            contEtiq++;
            return "ETQ" + contEtiq;
        }

        int AgregarLiteral(string lit)
        {
            literales.Add(lit);
            return literales.Count; // str1, str2, ...
        }

        // Salto condicional que funciona a cualquier distancia (el 8086 solo salta +-127 bytes)
        string SaltoLargo(string saltoSiVerdadero, string destino)
        {
            string et = NuevaEtiqueta();
            return I($"{saltoSiVerdadero} {et}") + I($"JMP {destino}") + Et(et);
        }

        // true si el resultado de esta comparacion debe guardarse en un temporal
        // (hay and/or/not despues, o se esta usando como valor en una asignacion)
        static bool UsaTemporal(List<string> p, int desde)
        {
            for (int k = desde + 1; k < p.Count; k++)
            {
                string t = p[k];
                if (EsMarca(t, "inicioSi") || EsMarca(t, "inicioMientras")) return false;
                if (EsLogico(t) || EsNegacion(t) || t == "=") return true;
            }
            return false;
        }

        static void Reemplazar(List<string> p, int idx, int cuantos, string nuevo)
        {
            p.RemoveRange(idx, cuantos);
            p.Insert(idx, nuevo);
        }

        // ------------------------------------------------------------------
        //  Registros del CPU para resultados intermedios
        //  bx, cx, di -> pool | ax, dx -> mul/div | si -> auxiliar | bp -> potencia
        //  (no nombres variables de tu lenguaje con estos nombres)
        // ------------------------------------------------------------------
        static readonly string[] poolRegistros = { "bx", "cx", "di" };
        List<string> regsLibres = new List<string>();
        HashSet<string> regsOcupados = new HashSet<string>();

        void ReiniciarRegistros()
        {
            regsLibres = poolRegistros.ToList();
            regsOcupados.Clear();
        }

        bool EsRegistro(string tok) { return regsOcupados.Contains(tok); }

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

        // ------------------------------------------------------------------
        //  Emision de instrucciones
        // ------------------------------------------------------------------
        string EmitirAritmetica(string op, string a, string b, out string resultado)
        {
            bool dbl = EsTokDoble(a) || EsTokDoble(b);
            a = Ent(a);
            b = Ent(b);

            if (op == "^") return EmitirPotencia(a, b, out resultado);

            var s = new StringBuilder();
            bool conmutativa = (op == "+" || op == "*");

            if (conmutativa && !EsRegistro(a) && EsRegistro(b))
            {
                string t = a; a = b; b = t;
            }

            bool cargarA = !EsRegistro(a);
            string destino = a;
            if (cargarA)
            {
                destino = TomarRegistro();
                if (destino == null) destino = NuevoTemp(); // sin registros: memoria
            }

            string w = EsRegistro(destino) ? destino : "ax";

            if (op == "+" || op == "-")
            {
                if (cargarA) s.Append(I($"mov {w}, {a}"));
                s.Append(I($"{(op == "+" ? "add" : "sub")} {w}, {b}"));
                if (w != destino) s.Append(I($"mov {destino}, {w}"));
            }
            else // * / %
            {
                s.Append(I($"mov ax, {a}"));
                if (dbl && op == "/")
                {
                    // (a * 100) / b  -> el resultado queda escalado x100
                    s.Append(I("mov si, 100"));
                    s.Append(I("imul si"));
                    if (EsInmediato(b))
                    {
                        s.Append(I($"mov si, {b}"));
                        s.Append(I("idiv si"));
                    }
                    else
                    {
                        s.Append(I($"idiv {b}"));
                    }
                }
                else
                {
                    string factor = b;
                    if (!EsRegistro(b))
                    {
                        s.Append(I($"mov si, {b}"));
                        factor = "si";
                    }
                    if (op == "*")
                    {
                        s.Append(I($"imul {factor}"));
                        if (dbl)
                        {
                            // (a * b) / 100 para volver a la escala x100
                            s.Append(I("mov si, 100"));
                            s.Append(I("idiv si"));
                        }
                    }
                    else
                    {
                        s.Append(I("cwd"));
                        s.Append(I($"idiv {factor}"));
                    }
                }
                s.Append(I($"mov {destino}, {(op == "%" ? "dx" : "ax")}"));
            }

            if (EsRegistro(b) && b != destino)
                LiberarRegistro(b);

            if (dbl) tokDoble.Add(destino); else tokDoble.Remove(destino);
            resultado = destino;
            return s.ToString();
        }

        string EmitirPotencia(string a, string b, out string resultado)
        {
            var s = new StringBuilder();
            string bucle = NuevaEtiqueta();
            string fin = NuevaEtiqueta();

            s.Append(I("push bp"));
            s.Append(I($"mov bp, {a}"));
            s.Append(I($"mov si, {b}"));
            s.Append(I("mov ax, 1"));
            s.Append(Et(bucle));
            s.Append(I("cmp si, 0"));
            s.Append(I($"jg {bucle}_C"));
            s.Append(I($"jmp {fin}"));
            s.Append(Et(bucle + "_C"));
            s.Append(I("imul bp"));
            s.Append(I("dec si"));
            s.Append(I($"jmp {bucle}"));
            s.Append(Et(fin));
            s.Append(I("pop bp"));

            string destino = EsRegistro(a) ? a : TomarRegistro();
            if (destino == null) destino = NuevoTemp();
            s.Append(I($"mov {destino}, ax"));

            if (EsRegistro(b) && b != destino)
                LiberarRegistro(b);

            resultado = destino;
            return s.ToString();
        }

        // cmp valido: no admite inmediato a la izquierda ni memoria contra memoria
        string EmitirCmp(string a, string b)
        {
            a = Ent(a);
            b = Ent(b);
            var s = new StringBuilder();
            string izq = a;

            bool aEsReg = EsRegistro(a);
            bool bMemoria = !EsInmediato(b) && !EsRegistro(b);

            if (!aEsReg && (EsInmediato(a) || bMemoria))
            {
                s.Append(I($"mov ax, {a}"));
                izq = "ax";
            }

            s.Append(I($"cmp {izq}, {b}"));
            LiberarRegistro(a);
            LiberarRegistro(b);
            return s.ToString();
        }

        // Deja 1 en 'temp' si se cumple el salto (flags ya puestos), 0 si no
        string EmitirBooleano(string saltoSiVerdadero, string temp)
        {
            string et = NuevaEtiqueta();
            return I("mov ax, 1")
                 + I($"{saltoSiVerdadero} {et}")
                 + I("mov ax, 0")
                 + Et(et)
                 + I($"mov {temp}, ax");
        }

        void EmitirImprimir(StringBuilder cod, string arg)
        {
            usaNuevaLinea = true;

            if (arg.StartsWith("\""))
            {
                int n = AgregarLiteral(arg);
                cod.Append(I($"mov dx, offset str{n}"));
                cod.Append(I("mov ah, 9"));
                cod.Append(I("int 21h"));
            }
            else if (arg.StartsWith("'"))
            {
                cod.Append(I($"mov dl, {arg}"));
                cod.Append(I("mov ah, 2"));
                cod.Append(I("int 21h"));
            }
            else if (TryNumero(arg, out _))
            {
                usaImprimirNum = true;
                cod.Append(I($"mov ax, {Ent(arg)}"));
                if (arg.Contains("."))
                {
                    usaImprimirDbl = true;
                    cod.Append(I("call IMPRIMIR_DBL"));
                }
                else
                {
                    cod.Append(I("call IMPRIMIR_NUM"));
                }
            }
            else
            {
                MarcarEnUso(arg);
                switch (TipoDe(arg))
                {
                    case "caracter":
                        cod.Append(I($"mov dl, {arg}"));
                        cod.Append(I("mov ah, 2"));
                        cod.Append(I("int 21h"));
                        break;
                    case "cadena":
                        cod.Append(I($"mov dx, {arg}"));
                        cod.Append(I("mov ah, 9"));
                        cod.Append(I("int 21h"));
                        break;
                    case "doble":
                        usaImprimirNum = true;
                        usaImprimirDbl = true;
                        cod.Append(I($"mov ax, {arg}"));
                        cod.Append(I("call IMPRIMIR_DBL"));
                        break;
                    default:
                        usaImprimirNum = true;
                        cod.Append(I($"mov ax, {arg}"));
                        cod.Append(I("call IMPRIMIR_NUM"));
                        break;
                }
            }
            cod.Append(I("call NUEVA_LINEA"));
        }

        void EmitirLeer(StringBuilder cod, string nombre)
        {
            MarcarEnUso(nombre);
            valoresConocidos.Remove(nombre);
            usaNuevaLinea = true;

            switch (TipoDe(nombre))
            {
                case "caracter":
                    cod.Append(I("mov ah, 1"));
                    cod.Append(I("int 21h"));
                    cod.Append(I($"mov {nombre}, al"));
                    cod.Append(I("call NUEVA_LINEA"));
                    break;
                case "cadena":
                    contBuffers++;
                    string buf = "buf" + contBuffers;
                    cod.Append(I($"mov dx, offset {buf}"));
                    cod.Append(I("mov ah, 0Ah"));
                    cod.Append(I("int 21h"));
                    cod.Append(I($"mov bl, {buf}[1]"));
                    cod.Append(I("xor bh, bh"));
                    cod.Append(I($"mov si, offset {buf}"));
                    cod.Append(I("mov byte ptr [bx+si+2], '$'"));
                    cod.Append(I("add si, 2"));
                    cod.Append(I($"mov {nombre}, si"));
                    cod.Append(I("call NUEVA_LINEA"));
                    break;
                case "doble":
                    usaLeerDbl = true;
                    cod.Append(I("call LEER_DBL"));
                    cod.Append(I($"mov {nombre}, ax"));
                    break;
                default:
                    usaLeerNum = true;
                    cod.Append(I("call LEER_NUM"));
                    cod.Append(I($"mov {nombre}, ax"));
                    break;
            }
        }

        // ------------------------------------------------------------------
        //  Generacion principal
        // ------------------------------------------------------------------
        public string GenerarCodigo(DataTable variables, List<string> postfijo)
        {
            postfijo = new List<string>(postfijo);
            tablaVars = variables;

            var cod = new StringBuilder();
            pilaBloques.Clear();
            sinoImpreso.Clear();
            valoresConocidos.Clear();
            tipos.Clear();
            literales.Clear();
            contBuffers = contTemp = maxTemp = contEtiq = contSi = contMientras = 0;
            condicionPendiente = false;
            usaImprimirNum = usaLeerNum = usaNuevaLinea = usaImprimirDbl = usaLeerDbl = false;
            tokDoble.Clear();
            metodoActual = "";
            ReiniciarRegistros();

            foreach (DataRow fila in variables.Rows)
            {
                if (fila["Tipo"].ToString() == "Proc") continue;
                tipos[fila["Variable"].ToString()] = fila["Tipo"].ToString();
                fila["En uso"] = "No";
            }

            bool hayMain = postfijo.Contains("inicio");

            // Arranque: inicializa DS y salta los metodos hasta MAIN
            cod.Append(Et("START"));
            cod.Append(I("mov ax, @data"));
            cod.Append(I("mov ds, ax"));
            if (hayMain)
            {
                cod.Append(I("jmp MAIN"));
            }
            else
            {
                cod.Append(I("mov ah, 4Ch"));
                cod.Append(I("int 21h"));
            }
            cod.Append(NL);

            for (int i = 0; i < postfijo.Count; i++)
            {
                string tok = postfijo[i];

                // ---------------- Metodos ----------------
                if (tok == "metodo")
                {
                    metodoActual = (i + 1 < postfijo.Count && postfijo[i + 1].Length > 7)
                        ? postfijo[i + 1].Substring(7)   // quita "metodo_"
                        : "Metodo";
                    valoresConocidos.Clear();
                    contTemp = 0;
                    ReiniciarRegistros();
                    cod.Append(metodoActual + " PROC" + NL);
                    i += 2; // salta "metodo_nombre" y "metodo_iniM"
                    continue;
                }
                if (tok == "metodo_finM")
                {
                    valoresConocidos.Clear();
                    cod.Append(I("ret"));
                    cod.Append(metodoActual + " ENDP" + NL + NL);
                    continue;
                }

                // ---------------- Programa principal ----------------
                if (tok == "inicio")
                {
                    valoresConocidos.Clear();
                    contTemp = 0;
                    ReiniciarRegistros();
                    cod.Append(Et("MAIN"));
                    continue;
                }
                if (tok == "fin")
                {
                    cod.Append(I("mov ah, 4Ch"));
                    cod.Append(I("int 21h"));
                    cod.Append(NL);
                    continue;
                }

                // ---------------- Bloques si / sino / mientras ----------------
                if (EsMarca(tok, "sino"))
                {
                    contTemp = 0;
                    valoresConocidos.Clear();
                    int num = pilaBloques.Count > 0 ? pilaBloques.Peek().num : contSi;
                    sinoImpreso.Add(num);
                    cod.Append(I($"JMP FIN_ELSE{num}"));
                    cod.Append(Et($"ELSE{num}"));
                    continue;
                }
                if (EsMarca(tok, "finsi"))
                {
                    valoresConocidos.Clear();
                    int num = pilaBloques.Count > 0 ? pilaBloques.Pop().num : contSi;
                    // sin sino, ELSEn es simplemente el final del bloque
                    cod.Append(Et(sinoImpreso.Contains(num) ? $"FIN_ELSE{num}" : $"ELSE{num}"));
                    continue;
                }
                if (EsMarca(tok, "si"))
                {
                    contTemp = 0;
                    contSi++;
                    pilaBloques.Push(("si", contSi));
                    cod.Append(Et($"IF{contSi}"));
                    continue;
                }
                if (EsMarca(tok, "mientras"))
                {
                    contTemp = 0;
                    valoresConocidos.Clear(); // el valor cambia en cada vuelta
                    contMientras++;
                    pilaBloques.Push(("mientras", contMientras));
                    cod.Append(Et($"WHILE{contMientras}"));
                    continue;
                }
                if (EsMarca(tok, "finmientras"))
                {
                    valoresConocidos.Clear();
                    int num = pilaBloques.Count > 0 ? pilaBloques.Pop().num : contMientras;
                    cod.Append(I($"JMP WHILE{num}"));
                    cod.Append(Et($"FIN_WHILE{num}"));
                    continue;
                }

                // ---------------- Fin de la condicion ----------------
                if (EsMarca(tok, "inicioSi") || EsMarca(tok, "inicioMientras"))
                {
                    if (pilaBloques.Count > 0 && i >= 1)
                    {
                        var bloque = pilaBloques.Peek();
                        string destino = bloque.tipo == "si" ? "ELSE" + bloque.num : "FIN_WHILE" + bloque.num;
                        string prev = postfijo[i - 1];

                        if (condicionPendiente)
                        {
                            // resultado booleano en un temporal: 0 = falso
                            cod.Append(I($"cmp {prev}, 0"));
                            cod.Append(SaltoLargo("JNE", destino));
                        }
                        else if (!EsComparador(prev))
                        {
                            // la condicion es un valor suelto (si (a) ...): falso si es 0
                            MarcarEnUso(prev);
                            string v = Resolver(prev);
                            if (TryNumero(v, out double cv))
                            {
                                if (cv == 0)
                                {
                                    cod.Append(I($"; condicion siempre falsa"));
                                    cod.Append(I($"JMP {destino}"));
                                }
                            }
                            else
                            {
                                cod.Append(EmitirCmp(v, "0"));
                                cod.Append(SaltoLargo("JNE", destino));
                            }
                        }
                    }
                    condicionPendiente = false;
                    valoresConocidos.Clear(); // dentro del bloque no se sabe por que rama se entra
                    ReiniciarRegistros();
                    continue;
                }

                // ---------------- Comparadores ----------------
                if (EsComparador(tok) && i >= 2)
                {
                    MarcarEnUso(postfijo[i - 2]);
                    MarcarEnUso(postfijo[i - 1]);
                    string a = Resolver(postfijo[i - 2]);
                    string b = Resolver(postfijo[i - 1]);

                    if (UsaTemporal(postfijo, i) || pilaBloques.Count == 0)
                    {
                        // el resultado se combina con and/or/not o se asigna: queda 0/1 en un temporal
                        string temp = NuevoTemp();
                        cod.Append(EmitirCmp(a, b));
                        cod.Append(EmitirBooleano(saltoVerdadero[tok], temp));
                        Reemplazar(postfijo, i - 2, 3, temp);
                        i -= 2;
                        condicionPendiente = true;
                    }
                    else
                    {
                        var bloque = pilaBloques.Peek();
                        string destino = bloque.tipo == "si" ? "ELSE" + bloque.num : "FIN_WHILE" + bloque.num;

                        if (TryNumero(a, out double ca) && TryNumero(b, out double cb))
                        {
                            // FOLDING relacional: se conoce el resultado ahora
                            if (Comparar(tok, ca, cb))
                            {
                                cod.Append(I($"; {a} {tok} {b} es verdadero"));
                            }
                            else
                            {
                                cod.Append(I($"; {a} {tok} {b} es falso"));
                                cod.Append(I($"JMP {destino}"));
                            }
                        }
                        else
                        {
                            cod.Append(EmitirCmp(a, b));
                            cod.Append(SaltoLargo(saltoVerdadero[tok], destino));
                        }
                    }
                    continue;
                }

                // ---------------- Not ----------------
                if (EsNegacion(tok) && i >= 1)
                {
                    MarcarEnUso(postfijo[i - 1]);
                    string a = Resolver(postfijo[i - 1]);
                    string temp = NuevoTemp();
                    cod.Append(EmitirCmp(a, "0"));
                    cod.Append(EmitirBooleano("JE", temp)); // not x = 1 si x == 0
                    Reemplazar(postfijo, i - 1, 2, temp);
                    i -= 1;
                    condicionPendiente = true;
                    continue;
                }

                // ---------------- And / Or ----------------
                if (EsLogico(tok) && i >= 2)
                {
                    string op = (tok == "y" || tok == "&&") ? "and" : "or";
                    string a = Resolver(postfijo[i - 2]);
                    string b = Resolver(postfijo[i - 1]);
                    string temp = NuevoTemp();

                    cod.Append(I($"mov ax, {a}"));
                    cod.Append(I($"{op} ax, {b}"));
                    cod.Append(I($"mov {temp}, ax"));

                    Reemplazar(postfijo, i - 2, 3, temp);
                    i -= 2;
                    condicionPendiente = true;
                    continue;
                }

                // ---------------- Llamada / leer / imprimir / inc / dec ----------------
                if (tok == "llamar" && i + 1 < postfijo.Count)
                {
                    valoresConocidos.Clear(); // el metodo puede modificar cualquier variable
                    cod.Append(I("call " + postfijo[i + 1]));
                    i += 1;
                    continue;
                }
                if (tok == "leer" && i + 1 < postfijo.Count)
                {
                    EmitirLeer(cod, postfijo[i + 1]);
                    i += 1;
                    continue;
                }
                if (tok == "imprimir" && i + 1 < postfijo.Count)
                {
                    EmitirImprimir(cod, postfijo[i + 1]);
                    i += 1;
                    continue;
                }
                if ((tok == "inc" || tok == "dec") && i + 2 < postfijo.Count)
                {
                    string variable = postfijo[i + 1];
                    string cantidad = Resolver(postfijo[i + 2]);
                    MarcarEnUso(variable);
                    MarcarEnUso(postfijo[i + 2]);
                    valoresConocidos.Remove(variable);

                    string instr = tok == "inc" ? "add" : "sub";
                    if (EsInmediato(cantidad))
                    {
                        string cant = Ent(cantidad);
                        if (TipoDe(variable) == "doble" && !cantidad.Contains(".") && TryNumero(cantidad, out double q))
                            cant = ((long)Math.Round(q * 100)).ToString(CultureInfo.InvariantCulture);
                        cod.Append(I($"{instr} {variable}, {cant}"));
                    }
                    else
                    {
                        cod.Append(I($"mov ax, {cantidad}"));
                        cod.Append(I($"{instr} {variable}, ax"));
                    }
                    i += 2;
                    continue;
                }

                // ---------------- Aritmetica (con folding) ----------------
                if (EsAritmetico(tok) && i >= 2)
                {
                    MarcarEnUso(postfijo[i - 2]);
                    MarcarEnUso(postfijo[i - 1]);
                    string a = Resolver(postfijo[i - 2]);
                    string b = Resolver(postfijo[i - 1]);

                    if (TryNumero(a, out double va) && TryNumero(b, out double vb)
                        && !((tok == "/" || tok == "%") && vb == 0)
                        && !(tok == "^" && (vb < 0 || vb != Math.Floor(vb))))
                    {
                        // Ambos son constantes: se calcula ahora y NO se genera codigo
                        bool enteros = !a.Contains(".") && !b.Contains(".");
                        string plegado = FormatearNumero(Operar(tok, va, vb, enteros));
                        if (!enteros && !plegado.Contains(".")) plegado += ".0";
                        Reemplazar(postfijo, i - 2, 3, plegado);
                    }
                    else
                    {
                        string res;
                        cod.Append(EmitirAritmetica(tok, a, b, out res));
                        Reemplazar(postfijo, i - 2, 3, res);
                    }
                    i -= 2;
                    continue;
                }

                // ---------------- Asignacion ----------------
                if (tok == "=" && i >= 2)
                {
                    string destino = postfijo[i - 2];
                    string origenTok = postfijo[i - 1];
                    MarcarEnUso(destino);
                    MarcarEnUso(origenTok);
                    string origen = Resolver(origenTok);
                    string tipo = TipoDe(destino);

                    if (tipo == "cadena")
                    {
                        // las cadenas son punteros a texto terminado en '$'
                        valoresConocidos.Remove(destino);
                        if (origen.StartsWith("\""))
                        {
                            int n = AgregarLiteral(origen);
                            cod.Append(I($"mov {destino}, offset str{n}"));
                        }
                        else if (EsRegistro(origen))
                        {
                            cod.Append(I($"mov {destino}, {origen}"));
                        }
                        else
                        {
                            cod.Append(I($"mov ax, {origen}"));
                            cod.Append(I($"mov {destino}, ax"));
                        }
                    }
                    else if (tipo == "caracter")
                    {
                        valoresConocidos.Remove(destino);
                        if (EsInmediato(origen))
                        {
                            cod.Append(I($"mov {destino}, {origen}"));
                        }
                        else
                        {
                            cod.Append(I($"mov al, {origen}"));
                            cod.Append(I($"mov {destino}, al"));
                        }
                    }
                    else // entero / doble (16 bits)
                    {
                        if (TryNumero(origen, out double valor))
                        {
                            cod.Append(I($"mov {destino}, {Ent(origen)}"));
                            valoresConocidos[destino] = tipo == "doble" ? Math.Truncate(valor * 100) / 100 : valor;
                        }
                        else if (EsRegistro(origen))
                        {
                            cod.Append(I($"mov {destino}, {origen}"));
                            valoresConocidos.Remove(destino);
                        }
                        else
                        {
                            // memoria a memoria no existe: se pasa por ax
                            cod.Append(I($"mov ax, {origen}"));
                            cod.Append(I($"mov {destino}, ax"));
                            valoresConocidos.Remove(destino);
                        }
                    }

                    ReiniciarRegistros();
                    contTemp = 0;
                    condicionPendiente = false;
                    continue;
                }
            }

            cod.Append(Ayudas());
            cod.Append("END START" + NL);

            // ---------------- Segmento de datos ----------------
            var res2 = new StringBuilder();
            res2.Append(".model small" + NL);
            res2.Append(".stack 100h" + NL);
            res2.Append(".data" + NL);

            bool hayCadenas = variables.Rows.Cast<DataRow>().Any(r =>
                r["Tipo"].ToString() == "cadena" && r["En uso"].ToString() == "Si");
            if (hayCadenas)
                res2.Append("STR_VACIO db '$'" + NL);

            foreach (DataRow row in variables.Rows)
            {
                if (row["Tipo"].ToString() == "Proc" || row["En uso"].ToString() != "Si") continue;
                string nombre = row["Variable"].ToString();

                switch (row["Tipo"].ToString())
                {
                    case "entero":
                    case "doble": // punto fijo: valor x 100 (2 decimales)
                        res2.Append($"{nombre} dw 0" + NL);
                        break;
                    case "caracter":
                        res2.Append($"{nombre} db ' '" + NL);
                        break;
                    case "cadena":
                        res2.Append($"{nombre} dw offset STR_VACIO" + NL);
                        break;
                }
            }

            for (int n = 0; n < literales.Count; n++)
            {
                string lit = literales[n];
                string texto = lit.Length >= 2 ? lit.Substring(1, lit.Length - 2) : "";
                res2.Append($"str{n + 1} db \"{texto}$\"" + NL);
            }

            for (int n = 1; n <= contBuffers; n++)
                res2.Append($"buf{n} db 50, 0, 52 dup('$')" + NL);

            for (int t = 1; t <= maxTemp; t++)
                res2.Append($"temp{t} dw 0" + NL);

            res2.Append(NL);
            res2.Append(".code" + NL);

            return res2.ToString() + cod.ToString();
        }

        // ------------------------------------------------------------------
        //  Rutinas de apoyo (solo se agregan si el programa las usa)
        // ------------------------------------------------------------------
        string Ayudas()
        {
            var s = new StringBuilder();

            if (usaNuevaLinea)
            {
                s.Append(string.Join(NL, new[]
                {
                    "NUEVA_LINEA PROC",
                    "    push ax",
                    "    push dx",
                    "    mov ah, 2",
                    "    mov dl, 13",
                    "    int 21h",
                    "    mov dl, 10",
                    "    int 21h",
                    "    pop dx",
                    "    pop ax",
                    "    ret",
                    "NUEVA_LINEA ENDP",
                    ""
                }) + NL);
            }

            if (usaImprimirNum)
            {
                // imprime AX como entero con signo
                s.Append(string.Join(NL, new[]
                {
                    "IMPRIMIR_NUM PROC",
                    "    push ax",
                    "    push bx",
                    "    push cx",
                    "    push dx",
                    "    cmp ax, 0",
                    "    jge H_IN_POS",
                    "    push ax",
                    "    mov dl, '-'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    pop ax",
                    "    neg ax",
                    "H_IN_POS:",
                    "    mov bx, 10",
                    "    xor cx, cx",
                    "H_IN_DIV:",
                    "    xor dx, dx",
                    "    div bx",
                    "    push dx",
                    "    inc cx",
                    "    cmp ax, 0",
                    "    jne H_IN_DIV",
                    "H_IN_SACAR:",
                    "    pop dx",
                    "    add dl, '0'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    loop H_IN_SACAR",
                    "    pop dx",
                    "    pop cx",
                    "    pop bx",
                    "    pop ax",
                    "    ret",
                    "IMPRIMIR_NUM ENDP",
                    ""
                }) + NL);
            }

            if (usaLeerNum)
            {
                // lee un entero con signo del teclado, resultado en AX
                s.Append(string.Join(NL, new[]
                {
                    "LEER_NUM PROC",
                    "    push bx",
                    "    push cx",
                    "    push dx",
                    "    xor bx, bx",
                    "    xor cx, cx",
                    "H_LN_CAR:",
                    "    mov ah, 1",
                    "    int 21h",
                    "    cmp al, 13",
                    "    je H_LN_FIN",
                    "    cmp al, '-'",
                    "    jne H_LN_DIG",
                    "    mov cx, 1",
                    "    jmp H_LN_CAR",
                    "H_LN_DIG:",
                    "    cmp al, '0'",
                    "    jb H_LN_CAR",
                    "    cmp al, '9'",
                    "    ja H_LN_CAR",
                    "    sub al, '0'",
                    "    xor ah, ah",
                    "    push ax",
                    "    mov ax, bx",
                    "    mov bx, 10",
                    "    mul bx",
                    "    pop bx",
                    "    add ax, bx",
                    "    mov bx, ax",
                    "    jmp H_LN_CAR",
                    "H_LN_FIN:",
                    "    cmp cx, 0",
                    "    je H_LN_POS",
                    "    neg bx",
                    "H_LN_POS:",
                    "    mov ax, bx",
                    "    call NUEVA_LINEA",
                    "    pop dx",
                    "    pop cx",
                    "    pop bx",
                    "    ret",
                    "LEER_NUM ENDP",
                    ""
                }) + NL);
            }

            if (usaImprimirDbl)
            {
                // imprime AX (valor x100) como decimal con 2 decimales, ej. 8433 -> 84.33
                s.Append(string.Join(NL, new[]
                {
                    "IMPRIMIR_DBL PROC",
                    "    push ax",
                    "    push bx",
                    "    push cx",
                    "    push dx",
                    "    cmp ax, 0",
                    "    jge H_ID_POS",
                    "    push ax",
                    "    mov dl, '-'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    pop ax",
                    "    neg ax",
                    "H_ID_POS:",
                    "    xor dx, dx",
                    "    mov bx, 100",
                    "    div bx",
                    "    push dx",
                    "    call IMPRIMIR_NUM",
                    "    mov dl, '.'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    pop ax",
                    "    xor dx, dx",
                    "    mov bx, 10",
                    "    div bx",
                    "    push dx",
                    "    mov dl, al",
                    "    add dl, '0'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    pop dx",
                    "    add dl, '0'",
                    "    mov ah, 2",
                    "    int 21h",
                    "    pop dx",
                    "    pop cx",
                    "    pop bx",
                    "    pop ax",
                    "    ret",
                    "IMPRIMIR_DBL ENDP",
                    ""
                }) + NL);
            }

            if (usaLeerDbl)
            {
                // lee un decimal (ej. 8.5 o -1) y lo deja en AX multiplicado por 100
                s.Append(string.Join(NL, new[]
                {
                    "LEER_DBL PROC",
                    "    push bx",
                    "    push cx",
                    "    push dx",
                    "    push si",
                    "    push di",
                    "    xor bx, bx",
                    "    xor cx, cx",
                    "    xor si, si",
                    "    xor di, di",
                    "H_LD_CAR:",
                    "    mov ah, 1",
                    "    int 21h",
                    "    cmp al, 13",
                    "    je H_LD_FIN",
                    "    cmp al, '-'",
                    "    jne H_LD_PUNTO",
                    "    mov cx, 1",
                    "    jmp H_LD_CAR",
                    "H_LD_PUNTO:",
                    "    cmp al, '.'",
                    "    jne H_LD_DIG",
                    "    mov di, 1",
                    "    jmp H_LD_CAR",
                    "H_LD_DIG:",
                    "    cmp al, '0'",
                    "    jb H_LD_CAR",
                    "    cmp al, '9'",
                    "    ja H_LD_CAR",
                    "    cmp di, 0",
                    "    je H_LD_ACUM",
                    "    cmp si, 2",
                    "    jae H_LD_CAR",
                    "    inc si",
                    "H_LD_ACUM:",
                    "    sub al, '0'",
                    "    xor ah, ah",
                    "    push ax",
                    "    mov ax, bx",
                    "    mov bx, 10",
                    "    mul bx",
                    "    pop bx",
                    "    add ax, bx",
                    "    mov bx, ax",
                    "    jmp H_LD_CAR",
                    "H_LD_FIN:",
                    "    cmp si, 2",
                    "    jae H_LD_SIGNO",
                    "    mov ax, bx",
                    "    mov dx, 10",
                    "    mul dx",
                    "    mov bx, ax",
                    "    inc si",
                    "    jmp H_LD_FIN",
                    "H_LD_SIGNO:",
                    "    cmp cx, 0",
                    "    je H_LD_POS",
                    "    neg bx",
                    "H_LD_POS:",
                    "    mov ax, bx",
                    "    call NUEVA_LINEA",
                    "    pop di",
                    "    pop si",
                    "    pop dx",
                    "    pop cx",
                    "    pop bx",
                    "    ret",
                    "LEER_DBL ENDP",
                    ""
                }) + NL);
            }

            return s.ToString();
        }
    }
}
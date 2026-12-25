<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                xmlns:a="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                exclude-result-prefixes="a x">
  <xsl:output method="xml" omit-xml-declaration="yes" />
  <xsl:template match="/">
    <settings>
      <xsl:for-each select="//a:ControlTemplate[starts-with(@x:Key, 'PAGE_')]">
        <page name="{substring-before(@x:Key, '.Content')}">
          <xsl:apply-templates select="*" />
        </page>
      </xsl:for-each>
    </settings>
  </xsl:template>

  <!-- Editors require a separate selection. Item templates contain user data. -->
  <xsl:template match="text()|a:DataTemplate|a:ControlTemplate|a:Style|*[@Name='PART_ProviderEditor'
    or @Name='PART_McpEditor' or @Name='PART_MemoryDetail' or @Name='PART_PersonaEditorSurface'
    or @Name='PART_ResponseRuleEditor']" />

  <xsl:template match="a:TextBlock[not(@Name) and @Classes='section']">
    <section title="{@Text}" />
  </xsl:template>

  <xsl:template match="a:TextBlock[not(@Name) and (@Classes='rowtitle' or @Classes='label')]
                      |a:CheckBox|a:RadioButton|a:Expander|a:Button">
    <xsl:variable name="title" select="(@Text|@Content[not(starts-with(., '{'))]|@Header|@AutomationProperties.Name|text()[normalize-space()])[1]" />
    <xsl:if test="$title and not(starts-with($title, '{'))">
      <row title="{$title}">
        <xsl:for-each select="ancestor::*[@Classes='settingrow' or @Classes='fieldrow'][1]//* | self::a:Expander//*">
          <xsl:variable name="hint" select="self::a:TextBlock[not(@Name) and starts-with(@Classes,'hint')]/@Text
                                            |self::a:ComboBoxItem/@Content" />
          <xsl:if test="$hint and not(starts-with($hint, '{'))">
            <hint><xsl:value-of select="$hint" /></hint>
          </xsl:if>
        </xsl:for-each>
      </row>
    </xsl:if>
    <xsl:apply-templates select="*" />
  </xsl:template>
</xsl:stylesheet>
